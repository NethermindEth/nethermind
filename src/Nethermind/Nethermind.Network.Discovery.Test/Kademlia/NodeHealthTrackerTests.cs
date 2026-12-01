// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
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

    private static (NodeHealthTracker<int, int, int> Tracker, RoutingTableStub Routing, IKademliaMessageSender<int, int> Sender) CreateTracker(
        int? toRefresh = null,
        int failureThreshold = 5,
        TimeSpan? refreshPingTimeout = null,
        IKademliaMessageSender<int, int>? sender = null,
        IEnumerable<int>? rejectedHashes = null)
    {
        RoutingTableStub routing = new() { ToRefresh = toRefresh };
        if (rejectedHashes is not null)
        {
            foreach (int rejected in rejectedHashes)
            {
                routing.RejectedHashes.Add(rejected);
            }
        }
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
    public async Task TryRefresh_ShouldRemoveStaleNode_WhenPingTimesOut(CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>())
            .Returns(false);

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);

        await AssertEventuallyAsync(() => routing.RemoveCalls.Contains(Stale), token);
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldKeepNode_WhenPingSucceeds(CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>()).Returns(true);

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);

        await AssertEventuallyAsync(() => routing.HasAddedNode(Stale), token);
        Assert.That(routing.RemoveCalls, Does.Not.Contain(Stale));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task OnIncomingMessageFrom_ShouldNotCancelPendingRefresh_WhenAddIsRejected(CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>())
            .Returns(false);

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender,
            rejectedHashes: [Stale]);

        tracker.OnIncomingMessageFrom(Remote);

        Assert.That(tracker.OnIncomingMessageFrom(Stale), Is.EqualTo(BucketAddResult.Rejected));

        await AssertEventuallyAsync(() => routing.RemoveCalls.Contains(Stale), token);
    }

    [Test]
    public void OnIncomingMessageFrom_ShouldNotClearFailureCount_WhenAddIsRejected()
    {
        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            failureThreshold: 1,
            rejectedHashes: [Remote]);

        tracker.OnRequestFailed(Remote);
        Assert.That(tracker.OnIncomingMessageFrom(Remote), Is.EqualTo(BucketAddResult.Rejected));
        tracker.OnRequestFailed(Remote);

        Assert.That(routing.RemoveCalls, Has.Count.EqualTo(1));
        Assert.That(routing.RemoveCalls[0], Is.EqualTo(Remote));
    }

    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(10000)]
    public async Task Dispose_ShouldCancelActiveRefreshWithoutRemovingNode(bool asyncDispose, CancellationToken token)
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

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldNotRemoveNode_WhenFreshLivenessOverlapsTheRemoveDecision(CancellationToken token)
    {
        TaskCompletionSource pingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource pingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            pingStarted.SetResult();
            await pingRelease.Task;
            return false;
        });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);
        await pingStarted.Task.WaitAsync(token);

        // A fresh message from the stale node parks mid-add: recorded in the table, verdict not yet returned,
        // so the liveness disarm has not run either.
        TaskCompletionSource addParked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource addRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        routing.ParkHash = Stale;
        routing.Parked = addParked;
        routing.ParkRelease = addRelease;
        Task freshAdd = Task.Run(() => tracker.OnIncomingMessageFrom(Stale));
        await addParked.Task.WaitAsync(token);

        // The earlier refresh ping times out while the fresh add is still in flight.
        pingRelease.SetResult();
        bool removedWhileOverlapping = false;
        for (int i = 0; i < 10; i++)
        {
            lock (routing.RemoveCalls)
            {
                if (routing.RemoveCalls.Contains(Stale)) removedWhileOverlapping = true;
            }
            if (removedWhileOverlapping) break;
            await Task.Delay(50, token);
        }

        if (removedWhileOverlapping)
        {
            addRelease.SetResult();
            Assert.Fail("A timed-out refresh removed an entry that a concurrent fresh message had just revalidated.");
        }

        addRelease.SetResult();
        await freshAdd.WaitAsync(token);
        tracker.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(routing.HasAddedNode(Stale), Is.True);
            Assert.That(routing.RemoveCalls, Does.Not.Contain(Stale));
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task OnRequestFailed_ShouldDisarmPendingRefresh_WhenThresholdEvictsTheNode(CancellationToken token)
    {
        TaskCompletionSource pingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource pingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.Ping(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            pingStarted.SetResult();
            await pingRelease.Task;
            return false;
        });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            failureThreshold: 1,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);
        await pingStarted.Task.WaitAsync(token);

        tracker.OnRequestFailed(Stale);
        tracker.OnRequestFailed(Stale);

        pingRelease.SetResult();
        tracker.Dispose();

        Assert.That(routing.RemoveCalls, Has.Exactly(1).EqualTo(Stale));
    }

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

        public HashSet<int> RejectedHashes { get; } = [];

        public List<(int Hash, int Node)> AddCalls { get; } = [];

        public List<int> RemoveCalls { get; } = [];

        /// <summary>Parks <see cref="TryAddOrRefresh"/> after the add is recorded but before the verdict returns,
        /// mimicking a message thread sitting between the table add and the liveness disarm.</summary>
        public int? ParkHash { get; set; }

        public TaskCompletionSource? Parked { get; set; }

        public TaskCompletionSource? ParkRelease { get; set; }

        public BucketAddResult TryAddOrRefresh(in int hash, int item, out int toRefresh)
        {
            if (RejectedHashes.Contains(hash))
            {
                toRefresh = default;
                return BucketAddResult.Rejected;
            }

            bool isFirstAdd;
            lock (AddCalls)
            {
                AddCalls.Add((hash, item));
                isFirstAdd = AddCalls.Count == 1;
            }

            if (hash == ParkHash)
            {
                Parked!.SetResult();
                ParkRelease!.Task.Wait();
            }

            if (isFirstAdd && ToRefresh is not null)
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
