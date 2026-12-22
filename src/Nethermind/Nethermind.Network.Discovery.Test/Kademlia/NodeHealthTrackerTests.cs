// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Kademlia;
using Nethermind.Stats.Model;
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
    public async Task TryRefresh_ShouldRemoveStaleNode_WhenPingTimesOut([Values] bool pingThrows, CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>())
            .Returns(pingThrows ? Task.FromException<bool>(new InvalidOperationException()) : Task.FromResult(false));

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            sender: sender);

        tracker.OnIncomingMessageFrom(Remote);

        await AssertEventuallyAsync(() => routing.RemoveCalls.Contains(Stale), token);
        _ = sender.Received(3).PingForRefresh(Stale, Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldKeepNode_WhenPingSucceeds([Values(0, 1, 2)] int missedPings, CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        bool[] answers = [.. Enumerable.Repeat(false, missedPings), true];
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(answers[0], answers[1..]);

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
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>())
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

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldKeepNode_WhenPingDoesNotComplete([Values] bool timesOut, CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>())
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
        _ = sender.Received(1).PingForRefresh(Stale, Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldStop_WhenLaterRefreshOfSameNodeStarted([Values] PingOutcome firstPing, CancellationToken token)
    {
        List<TaskCompletionSource<bool>> pings = [];
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(call =>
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

        // The second refresh still owns the node, so its missed answer reaches the failure threshold and evicts it.
        lock (pings) pings[1].SetResult(false);
        await AssertEventuallyAsync(() => routing.RemoveCalls.Contains(Stale), token);
        // Wait past all refresh attempts, so a retry after the missed answer would be seen.
        await Task.Delay(TimeSpan.FromMilliseconds(600), token);

        await tracker.DisposeAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PingCount(), Is.EqualTo(2));
            Assert.That(routing.RemoveCalls, Has.Exactly(1).EqualTo(Stale));
        }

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
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(Task.FromException<bool>(new InvalidOperationException()));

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

        _ = sender.Received(1).PingForRefresh(Stale, Arg.Any<CancellationToken>());
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Dispose_ShouldCancelActiveRefreshWithoutRemovingNode([Values] bool asyncDispose, CancellationToken token)
    {
        TaskCompletionSource pingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource pingCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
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

    [Test]
    public void OnRequestFailed_ShouldEvictOnlyAfterFailuresAccumulate()
    {
        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(failureThreshold: 2);

        tracker.OnRequestFailed(Remote);
        tracker.OnRequestFailed(Remote);

        Assert.That(routing.RemoveCalls, Is.Empty);

        tracker.OnRequestFailed(Remote);

        Assert.That(routing.RemoveCalls, Has.Count.EqualTo(1));
        Assert.That(routing.RemoveCalls[0], Is.EqualTo(Remote));
    }

    [Test]
    public void OnRequestFailed_ShouldIgnoreFailureForAnotherEndpointOfTheRetainedIdentity()
    {
        IPEndPoint retainedEndpoint = new(IPAddress.Parse("192.0.2.11"), 30304);
        Node retained = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, retainedEndpoint);
        Node otherEndpoint = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, new IPEndPoint(IPAddress.Parse("192.0.2.12"), 30304));
        ValueHash256 retainedHash = retained.Id.Hash.ValueHash256;
        (NodeHealthTracker<PublicKey, Node, ValueHash256> tracker, KBucketTree<Node, ValueHash256> routing) =
            CreateNodeTracker(failureThreshold: 1);
        routing.TryAddOrRefresh(retainedHash, retained, out _);

        tracker.OnRequestFailed(otherEndpoint);
        tracker.OnRequestFailed(otherEndpoint);

        Assert.That(routing.TryGet(retainedHash, out _), Is.True);
    }

    [Test]
    public void OnRequestFailed_ShouldIgnoreFailureForLinkLocalEndpointOnAnotherScope()
    {
        IPEndPoint retainedEndpoint = new(IPAddress.Parse("fe80::2%3"), 30304);
        Node retained = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, retainedEndpoint);
        Node otherScope = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, new IPEndPoint(IPAddress.Parse("fe80::2%4"), 30304));
        ValueHash256 retainedHash = retained.Id.Hash.ValueHash256;
        (NodeHealthTracker<PublicKey, Node, ValueHash256> tracker, KBucketTree<Node, ValueHash256> routing) =
            CreateNodeTracker(failureThreshold: 1);
        routing.TryAddOrRefresh(retainedHash, retained, out _);

        tracker.OnRequestFailed(otherScope);
        tracker.OnRequestFailed(otherScope);

        Assert.That(routing.TryGet(retainedHash, out _), Is.True);
    }

    [Test]
    public void OnRequestFailed_ShouldEvictRetainedNode_WhenFailureIsAtItsEndpoint()
    {
        IPEndPoint retainedEndpoint = new(IPAddress.Parse("192.0.2.11"), 30304);
        Node retained = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, retainedEndpoint);
        Node sameEndpoint = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, retainedEndpoint);
        ValueHash256 retainedHash = retained.Id.Hash.ValueHash256;
        (NodeHealthTracker<PublicKey, Node, ValueHash256> tracker, KBucketTree<Node, ValueHash256> routing) =
            CreateNodeTracker(failureThreshold: 1);
        routing.TryAddOrRefresh(retainedHash, retained, out _);

        tracker.OnRequestFailed(sameEndpoint);
        tracker.OnRequestFailed(sameEndpoint);

        Assert.That(routing.TryGet(retainedHash, out _), Is.False);
    }

    [Test]
    [CancelAfter(10000)]
    public async Task Refresh_ShouldPreserveKnownTcpPort_WhenPongArrivesFromSameDiscoveryEndpoint(CancellationToken token)
    {
        IPAddress address = IPAddress.Parse("192.0.2.11");
        Node incumbent = new(TestItem.PublicKeyB, new IPEndPoint(address, 30303), 30304);
        Node other = new(TestItem.PublicKeyC, "192.0.2.12", 30303, 30304);
        Node pongNode = Node.FromDiscoveryEndpoint(TestItem.PublicKeyB, new IPEndPoint(address, 30304));
        ValueHash256 incumbentHash = incumbent.Id.Hash.ValueHash256;
        TaskCompletionSource pongHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IKademliaMessageSender<PublicKey, Node> sender = Substitute.For<IKademliaMessageSender<PublicKey, Node>>();
        (NodeHealthTracker<PublicKey, Node, ValueHash256> tracker, KBucketTree<Node, ValueHash256> routing) =
            CreateNodeTracker(
                failureThreshold: 1,
                sender: sender,
                configure: config =>
                {
                    config.KSize = 1;
                    config.Beta = -100;
                    config.RefreshPingDelay = TimeSpan.Zero;
                });
        sender.PingForRefresh(incumbent, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                tracker.OnIncomingMessageFrom(pongNode);
                pongHandled.TrySetResult();
                return Task.FromResult(true);
            });

        tracker.OnIncomingMessageFrom(incumbent);
        tracker.OnIncomingMessageFrom(other);
        await pongHandled.Task.WaitAsync(token);
        tracker.Dispose();

        Assert.That(routing.TryGet(incumbentHash, out Node? retained), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retained!.Port, Is.EqualTo(30303));
            Assert.That(retained.DiscoveryPort, Is.EqualTo(30304));
        }
    }

    private static (NodeHealthTracker<PublicKey, Node, ValueHash256> Tracker, KBucketTree<Node, ValueHash256> Routing) CreateNodeTracker(
        int failureThreshold,
        IKademliaMessageSender<PublicKey, Node>? sender = null,
        Action<KademliaConfig<Node>>? configure = null)
    {
        Node currentNode = new(TestItem.PublicKeyA, "192.0.2.10", 30304, true);
        KademliaConfig<Node> config = DiscoveryKademliaConfigFactory.Create(currentNode, [], new DiscoveryConfig());
        config.NodeRequestFailureThreshold = failureThreshold;
        configure?.Invoke(config);
        FromKeyNodeHashProvider<PublicKey, Node, ValueHash256> nodeHashProvider = new(new PublicKeyKeyOperator());
        KBucketTree<Node, ValueHash256> routing = new(config, nodeHashProvider, ValueHash256KademliaDistance.Instance);
        NodeHealthTracker<PublicKey, Node, ValueHash256> tracker = new(
            config,
            routing,
            nodeHashProvider,
            sender ?? Substitute.For<IKademliaMessageSender<PublicKey, Node>>());
        return (tracker, routing);
    }

    [Test]
    [CancelAfter(10000)]
    public async Task TryRefresh_ShouldNotRemoveNode_WhenFreshLivenessOverlapsTheRemoveDecision(CancellationToken token)
    {
        TaskCompletionSource pingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource pingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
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
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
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

    [Test]
    [CancelAfter(10000)]
    public async Task RefreshAsync_ShouldNotEvictOnCompletion_WhenASecondRegistrationReplacedTheFirst(CancellationToken token)
    {
        TaskCompletionSource firstPingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // No RunContinuationsAsynchronously on the releases: completing one resumes the parked refresh inline, so
        // this test can assert on its outcome before releasing the other probe instead of racing the two.
#pragma warning disable NETH006 // Inline continuations order the superseded refresh's completion before the newer probe.
        TaskCompletionSource firstPingRelease = new();
#pragma warning restore NETH006
        TaskCompletionSource secondPingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondPingCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondPingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int pingCount = 0;
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (Interlocked.Increment(ref pingCount) == 1)
            {
                firstPingStarted.SetResult();
                await firstPingRelease.Task;
                return false;
            }

            secondPingStarted.TrySetResult();
            try
            {
                // Only a disposal that still tracks this registration cancels the refresh token.
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            }
            catch (OperationCanceledException)
            {
                secondPingCancelled.SetResult();
            }

            await secondPingRelease.Task;
            throw new InvalidOperationException("Simulated refresh ping failure after cancellation.");
        });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            failureThreshold: 1,
            refreshPingTimeout: TimeSpan.FromSeconds(2),
            sender: sender);
        routing.ScriptedVerdicts = new Queue<BucketAddResult>(
            [BucketAddResult.Full, BucketAddResult.Refreshed, BucketAddResult.Full]);

        // The bucket reports the stale node as its refresh candidate: the first refresh registers and parks in its ping.
        tracker.OnIncomingMessageFrom(Remote);
        await firstPingStarted.Task.WaitAsync(token);

        // Fresh liveness from the stale node disarms the first registration's in-flight marker.
        tracker.OnIncomingMessageFrom(Stale);

        // The bucket reports the stale node again: a second refresh registers and parks in its ping.
        tracker.OnIncomingMessageFrom(Remote);
        await secondPingStarted.Task.WaitAsync(token);

        // The superseded refresh completes. It must not consume the newer registration's marker and evict the node
        // that the newer refresh is still validating. The inline release has run its completion path by now.
        firstPingRelease.SetResult();
        Assert.That(routing.RemoveCalls, Is.Empty,
            "A superseded refresh evicted a node that a newer registration was still validating.");

        // One real failure, so the newer registration's failure is the one that evicts the node.
        tracker.OnRequestFailed(Stale);

        // The newer refresh must still be tracked: disposal has to wait for it rather than return early.
        Task disposeTask = Task.Run(tracker.Dispose, token);
        Assert.That(await Task.WhenAny(secondPingCancelled.Task, disposeTask), Is.SameAs(secondPingCancelled.Task),
            "Disposal did not wait for the newer refresh; the superseded refresh untracked it.");

        // The active registration's completion evicts exactly once.
        secondPingRelease.SetResult();
        await disposeTask.WaitAsync(token);

        Assert.That(routing.RemoveCalls, Has.Count.EqualTo(1));
        Assert.That(routing.RemoveCalls[0], Is.EqualTo(Stale));
    }

    [Test]
    [CancelAfter(10000)]
    public async Task RefreshAsync_ShouldNotDisarmNewerMarker_WhenSupersededPingSucceedsAfterReplacement(CancellationToken token)
    {
        TaskCompletionSource firstPingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // No RunContinuationsAsynchronously on the releases: completing one resumes the parked refresh inline, so
        // the superseded refresh's completion cannot race the newer probe's completion.
#pragma warning disable NETH006 // Inline continuations order the superseded refresh's completion before the newer probe.
        TaskCompletionSource firstPingRelease = new();
#pragma warning restore NETH006
        TaskCompletionSource secondPingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable NETH006 // Inline continuations order the superseded refresh's completion before the newer probe.
        TaskCompletionSource secondPingRelease = new();
#pragma warning restore NETH006
        int pingCount = 0;
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (Interlocked.Increment(ref pingCount) == 1)
            {
                firstPingStarted.SetResult();
                await firstPingRelease.Task;
                return true;
            }

            secondPingStarted.TrySetResult();
            await secondPingRelease.Task;
            return false;
        });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            refreshPingTimeout: TimeSpan.FromSeconds(2),
            sender: sender);
        routing.ScriptedVerdicts = new Queue<BucketAddResult>(
            [BucketAddResult.Full, BucketAddResult.Refreshed, BucketAddResult.Full]);

        // The bucket reports the stale node as its refresh candidate: the first refresh registers and parks in its ping.
        tracker.OnIncomingMessageFrom(Remote);
        await firstPingStarted.Task.WaitAsync(token);

        // Fresh liveness from the stale node disarms the first registration's in-flight marker.
        tracker.OnIncomingMessageFrom(Stale);

        // The bucket reports the stale node again: a second refresh registers and parks in its ping.
        tracker.OnIncomingMessageFrom(Remote);
        await secondPingStarted.Task.WaitAsync(token);

        // The superseded refresh's ping succeeds. It must not replay receipt-time liveness and strip
        // the newer registration's marker: the newer refresh is still validating the node. The inline
        // release has run its completion path by now.
        firstPingRelease.SetResult();
        Assert.That(routing.RemoveCalls, Is.Empty,
            "A superseded refresh success disarmed the newer registration's marker.");

        // The newer registration survived: its own completion evicts exactly once for the stale node.
        // A superseded success that disarmed the marker by hash would leave this at zero.
        secondPingRelease.SetResult();
        await AssertEventuallyAsync(() => routing.RemoveCalls.Count == 1, token);

        Assert.That(routing.RemoveCalls, Has.Count.EqualTo(1));
        Assert.That(routing.RemoveCalls[0], Is.EqualTo(Stale));

        tracker.Dispose();
    }

    [Test]
    [CancelAfter(10000)]
    public Task RefreshAsync_ShouldNotChargeFailure_WhenSupersededPingThrowsAfterReplacement(CancellationToken token) =>
        AssertSupersededPingIsNotCharged(
            () => Task.FromException<bool>(new InvalidOperationException("Simulated refresh ping failure.")),
            "A superseded refresh's failed ping charged a failure that evicted a node a newer registration was still validating.",
            token);

    [Test]
    [CancelAfter(10000)]
    public async Task RefreshAsync_ShouldEvict_WhenOwnedPingThrowsAtThreshold(CancellationToken token)
    {
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new InvalidOperationException("Simulated refresh ping failure.")));

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            failureThreshold: 1,
            sender: sender);

        // One earlier real failure, so the owned ping's fault is the one that reaches the threshold.
        tracker.OnRequestFailed(Stale);
        tracker.OnIncomingMessageFrom(Remote);

        await AssertEventuallyAsync(() => routing.RemoveCalls.Contains(Stale), token);
        tracker.Dispose();

        Assert.That(routing.RemoveCalls, Has.Exactly(1).EqualTo(Stale));
    }

    [Test]
    [CancelAfter(10000)]
    public Task RefreshAsync_ShouldNotChargeFailure_WhenSupersededPingTimesOutAfterReplacement(CancellationToken token) =>
        AssertSupersededPingIsNotCharged(
            static () => Task.FromResult(false),
            "A superseded refresh's timed-out ping charged a failure that evicted a node a newer registration was still validating.",
            token);

    [Test]
    [CancelAfter(10000)]
    public async Task RefreshAsync_ShouldEvict_WhenOwnedPingTimesOutAtThreshold(CancellationToken token)
    {
        TaskCompletionSource pingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int refreshPings = 0;
        AdapterFaithfulSender sender = new(
            ping: (_, _) => Task.FromResult(false),
            pingForRefresh: async (_, _) =>
            {
                Interlocked.Increment(ref refreshPings);
                await pingRelease.Task;
                return false;
            });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            failureThreshold: 1,
            sender: sender);

        // One earlier real failure, so the owned ping's timeout is the one that reaches the threshold.
        tracker.OnRequestFailed(Stale);
        tracker.OnIncomingMessageFrom(Remote);

        pingRelease.SetResult();
        await AssertEventuallyAsync(() => routing.RemoveCalls.Contains(Stale), token);
        // Wait past all refresh attempts, so a ping to the evicted node would be seen.
        await Task.Delay(TimeSpan.FromMilliseconds(600), token);
        tracker.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(routing.RemoveCalls, Has.Exactly(1).EqualTo(Stale));
            Assert.That(refreshPings, Is.EqualTo(1), "Refresh sent another probe after the missed ping reached the failure threshold.");
        }
    }

    [Test]
    [CancelAfter(10000)]
    public async Task RefreshAsync_ShouldNotStripNewerMarker_WhenSupersededRefreshIsCancelled(CancellationToken token)
    {
        TaskCompletionSource firstPingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstPingCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondPingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondPingCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondPingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int pingCount = 0;
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (Interlocked.Increment(ref pingCount) == 1)
            {
                CancellationToken pingToken = call.Arg<CancellationToken>();
                firstPingStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, pingToken);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    firstPingCancelled.SetResult();
                    throw;
                }
            }

            secondPingStarted.TrySetResult();
            try
            {
                // Only a disposal that still tracks this registration cancels the refresh token.
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            }
            catch (OperationCanceledException)
            {
                secondPingCancelled.SetResult();
            }

            await secondPingRelease.Task;
            throw new InvalidOperationException("Simulated refresh ping failure after cancellation.");
        });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            failureThreshold: 1,
            refreshPingTimeout: TimeSpan.FromSeconds(2),
            sender: sender);
        routing.ScriptedVerdicts = new Queue<BucketAddResult>(
            [BucketAddResult.Full, BucketAddResult.Refreshed, BucketAddResult.Full]);

        // The first refresh registers; its ping observes the cancellation token.
        tracker.OnIncomingMessageFrom(Remote);
        await firstPingStarted.Task.WaitAsync(token);

        // Fresh liveness from the stale node disarms the first registration's marker.
        tracker.OnIncomingMessageFrom(Stale);

        // The bucket reports the stale node again: a newer refresh registers; its ping ignores the token.
        tracker.OnIncomingMessageFrom(Remote);
        await secondPingStarted.Task.WaitAsync(token);

        // One real failure, so the newer registration's failure is the one that evicts the node.
        tracker.OnRequestFailed(Stale);

        // Disposal cancels: the superseded refresh unwinds through its cancellation path, which must leave
        // the newer registration's marker in place.
        Task disposeTask = Task.Run(tracker.Dispose, token);
        await firstPingCancelled.Task.WaitAsync(token);

        // The newer refresh must remain tracked and awaited by disposal.
        Assert.That(await Task.WhenAny(secondPingCancelled.Task, disposeTask), Is.SameAs(secondPingCancelled.Task),
            "Disposal did not wait for the newer refresh after the superseded refresh was cancelled.");

        // The newer registration still owns its marker, so its failed validation must evict exactly once.
        // A superseded refresh that removed the marker by hash on its cancellation path would leave this at zero.
        secondPingRelease.SetResult();
        await disposeTask.WaitAsync(token);

        Assert.That(routing.RemoveCalls, Has.Count.EqualTo(1));
        Assert.That(routing.RemoveCalls[0], Is.EqualTo(Stale));
    }

    /// <summary>
    /// Drives two refresh registrations for the stale node: fresh liveness supersedes the first, the second is
    /// parked. The superseded probe's outcome must neither charge nor evict the node the newer registration is
    /// validating; the newer probe's completion evicts exactly once.
    /// </summary>
    /// <remarks>
    /// The releases resume their parked refresh inline, so the superseded outcome is fully handled before the
    /// newer probe is released and cannot race it.
    /// </remarks>
    private static async Task AssertSupersededPingIsNotCharged(
        Func<Task<bool>> supersededPing,
        string earlyEvictionFailure,
        CancellationToken token)
    {
        TaskCompletionSource firstPingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable NETH006 // Inline continuations order the superseded refresh's completion before the newer probe.
        TaskCompletionSource firstPingRelease = new();
#pragma warning restore NETH006
        TaskCompletionSource secondPingStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable NETH006 // Inline continuations order the superseded refresh's completion before the newer probe.
        TaskCompletionSource secondPingRelease = new();
#pragma warning restore NETH006
        int pingCount = 0;
        IKademliaMessageSender<int, int> sender = Substitute.For<IKademliaMessageSender<int, int>>();
        sender.PingForRefresh(Stale, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref pingCount) == 1)
            {
                firstPingStarted.SetResult();
                await firstPingRelease.Task;
                return await supersededPing();
            }

            secondPingStarted.TrySetResult();
            await secondPingRelease.Task;
            return false;
        });

        (NodeHealthTracker<int, int, int> tracker, RoutingTableStub routing, _) = CreateTracker(
            toRefresh: Stale,
            failureThreshold: 1,
            refreshPingTimeout: TimeSpan.FromSeconds(2),
            sender: sender);
        routing.ScriptedVerdicts = new Queue<BucketAddResult>(
            [BucketAddResult.Full, BucketAddResult.Refreshed, BucketAddResult.Full]);

        // The bucket reports the stale node as its refresh candidate: the first refresh registers and parks in its ping.
        tracker.OnIncomingMessageFrom(Remote);
        await firstPingStarted.Task.WaitAsync(token);

        // Fresh liveness from the stale node disarms the first registration's marker and clears its failures.
        tracker.OnIncomingMessageFrom(Stale);

        // The bucket reports the stale node again: a second refresh registers and parks in its ping.
        tracker.OnIncomingMessageFrom(Remote);
        await secondPingStarted.Task.WaitAsync(token);

        // One real concurrent failure, so the superseded ping's stale outcome would be the one reaching threshold.
        tracker.OnRequestFailed(Stale);

        // The superseded probe must not charge the revalidated identity, strip the newer registration's marker,
        // or evict the node the newer refresh is still validating.
        firstPingRelease.SetResult();
        Assert.That(routing.RemoveCalls, Is.Empty, earlyEvictionFailure);

        // The newer registration survived: its own completion evicts exactly once.
        secondPingRelease.SetResult();
        await AssertEventuallyAsync(() => routing.RemoveCalls.Count == 1, token);

        Assert.That(routing.RemoveCalls, Has.Count.EqualTo(1));
        Assert.That(routing.RemoveCalls[0], Is.EqualTo(Stale));

        tracker.Dispose();
    }

    private sealed class AdapterFaithfulSender(
        Func<int, CancellationToken, Task<bool>> ping,
        Func<int, CancellationToken, Task<bool>> pingForRefresh) : IKademliaMessageSender<int, int>
    {
        public Task<bool> Ping(int receiver, CancellationToken token) => ping(receiver, token);

        public Task<bool> PingForRefresh(int receiver, CancellationToken token) => pingForRefresh(receiver, token);

        public Task<int[]?> FindNeighbours(int receiver, int target, CancellationToken token) =>
            Task.FromResult<int[]?>(null);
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

        public HashSet<int> RejectedHashes { get; } = [];

        public List<(int Hash, int Node)> AddCalls { get; } = [];

        public List<int> RemoveCalls { get; } = [];

        /// <summary>Serves these verdicts in order, before the default first-add logic applies.</summary>
        public Queue<BucketAddResult>? ScriptedVerdicts { get; set; }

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

            lock (AddCalls)
            {
                AddCalls.Add((hash, item));
            }

            if (hash == ParkHash)
            {
                (Parked ?? throw new InvalidOperationException("ParkHash requires Parked.")).SetResult();
                (ParkRelease ?? throw new InvalidOperationException("ParkHash requires ParkRelease.")).Task.Wait();
            }

            if (ScriptedVerdicts is not null && ScriptedVerdicts.TryDequeue(out BucketAddResult scripted))
            {
                toRefresh = scripted == BucketAddResult.Full ? ToRefresh.GetValueOrDefault() : default;
                return scripted;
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

        public bool TryGet(in int hash, out int node)
        {
            node = default;
            return false;
        }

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
