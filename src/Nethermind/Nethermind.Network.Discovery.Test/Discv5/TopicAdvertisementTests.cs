// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Network.Discovery.Test.Discv5.TopicTestNodes;

namespace Nethermind.Network.Discovery.Test.Discv5;

[CancelAfter(10_000)]
public class TopicAdvertisementTests
{
    private static readonly Hash256 Topic = Hash256.Zero;
    private static readonly TopicRegistrationResult Admitted = new(true, [], TimeSpan.MaxValue, []);

    [Test]
    public async Task Rotates_buckets_limits_active_and_standby_and_promotes_on_removal(CancellationToken token)
    {
        Node[] far = Nodes(0, 31);
        Node[] near = Nodes(1, 2);
        await using Advertiser advertiser = new([.. near, .. far, far[0], CreateNode(0)]);
        await advertiser.Idle(token);

        Request[] sent = advertiser.Sent.ToArray();
        Assert.That(sent, Has.Length.EqualTo(12));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent.Select(r => r.Node), Is.EqualTo(new[] { far[0], near[0], far[1], near[1] }.Concat(far[2..10])));
            Assert.That(sent[0].Distances, Is.EqualTo(Enumerable.Range(239, 17).Reverse()));
        }

        advertiser.Remove(far[0]);
        await advertiser.Idle(token);
        Assert.That(advertiser.Sent, Has.Count.EqualTo(13));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(advertiser.Sent[^1].Node, Is.SameAs(far[10]));
            Assert.That(advertiser.Sent[^1].Distances, Is.EqualTo(Enumerable.Range(239, 18).Reverse()));
        }
    }

    [Test]
    public async Task Ticket_retries_do_not_wait_for_an_unresponsive_peer_and_limit_referrals_per_bucket(CancellationToken token)
    {
        Node[] nodes = Nodes(0, 5);
        TaskCompletionSource<TopicRegistrationResult?> stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Advertiser advertiser = new(nodes[..2], request =>
        {
            if (request.Node == nodes[0]) return stalled.Task.WaitAsync(request.Token);
            if (request.Node != nodes[1]) return Reply(Admitted);
            return request.Ticket switch
            {
                [] => Reply(new(false, [1], TimeSpan.Zero, nodes[2..4])),
                [1] => Reply(new(false, [2], TimeSpan.FromSeconds(3), [nodes[4]])),
                _ => Reply(Admitted)
            };
        });

        TimeSpan first = await advertiser.Idle(token);
        Assert.That(first, Is.EqualTo(TimeSpan.FromSeconds(1)));
        TimeSpan second = await advertiser.Advance(first, token);
        Assert.That(second, Is.EqualTo(TimeSpan.FromSeconds(3)));
        await advertiser.Advance(second, token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(advertiser.Sent.Select(r => r.Node), Is.EqualTo(new[] { nodes[0], nodes[1], nodes[2], nodes[1], nodes[1] }));
            Assert.That(advertiser.Sent.Select(r => r.Ticket), Is.EqualTo(new byte[][] { [], [], [], [1], [2] }));
        }
    }

    [Test]
    public async Task Due_ticket_precedes_first_contact_when_a_request_slot_opens(CancellationToken token)
    {
        Node[] nodes = Nodes(0, 6);
        TaskCompletionSource<TopicRegistrationResult?> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<TopicRegistrationResult?> stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Advertiser advertiser = new(nodes, request =>
        {
            if (request.Node == nodes[0] && request.Ticket.Length == 0) return Reply(new(false, [1], TimeSpan.FromSeconds(1), []));
            if (request.Node == nodes[1]) return release.Task.WaitAsync(request.Token);
            return stalled.Task.WaitAsync(request.Token);
        });

        await advertiser.Idle(token);
        await advertiser.Advance(TimeSpan.FromSeconds(1), token);
        Assert.That(advertiser.Sent, Has.Count.EqualTo(5));
        release.SetResult(Admitted);
        await advertiser.Idle(token);
        Assert.That(advertiser.Sent, Has.Count.EqualTo(6));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(advertiser.Sent[^1].Node, Is.SameAs(nodes[0]));
            Assert.That(advertiser.Sent[^1].Ticket, Is.EqualTo(new byte[] { 1 }));
        }
    }

    [Test]
    public async Task Locally_unsent_registration_retries_the_same_ticket(CancellationToken token)
    {
        int calls = 0;
        await using Advertiser advertiser = new([CreateNode(1)], _ => ++calls switch
        {
            1 => Reply(new(false, [1], TimeSpan.FromSeconds(2), [])),
            2 => throw new KademliaRequestNotSentException(),
            _ => Reply(Admitted)
        });

        TimeSpan delay = await advertiser.Idle(token);
        TimeSpan retry = await advertiser.Advance(delay, token);
        Assert.That(retry, Is.EqualTo(TimeSpan.FromSeconds(1)));
        await advertiser.Advance(retry, token);
        Assert.That(advertiser.Sent.Select(r => r.Ticket), Is.EqualTo(new byte[][] { [], [1], [1] }));
    }

    public enum Failure { Timeout, Rejected, Overloaded, Exception }

    [Test]
    public async Task Unavailable_registrar_is_excluded_for_one_lifetime([Values] Failure failure, CancellationToken token)
    {
        Node node = CreateNode(1);
        await using Advertiser advertiser = new([node], _ => failure switch
        {
            Failure.Timeout => Reply(null),
            Failure.Rejected => Reply(new(false, [], TimeSpan.Zero, [])),
            Failure.Overloaded => Reply(new(false, [1], TimeSpan.MaxValue, [])),
            _ => throw new TimeoutException()
        });

        await advertiser.Idle(token);
        await advertiser.Advance(TimeSpan.FromMinutes(14), token);
        Assert.That(advertiser.Sent, Has.Count.EqualTo(1));
        await advertiser.Advance(TimeSpan.FromMinutes(1), token);
        Assert.That(advertiser.Sent.Select(r => r.Ticket), Is.EqualTo(new byte[][] { [], [] }));
    }

    [Test]
    public async Task Stale_ticket_target_is_skipped_without_excluding_a_fresh_record(CancellationToken token)
    {
        Node node = CreateNode(1);
        await using Advertiser advertiser = new([node], _ => Reply(new(false, [1], TimeSpan.FromSeconds(1), [])));
        TimeSpan delay = await advertiser.Idle(token);
        node.ObserveEnrSequence(2);
        await advertiser.Advance(delay, token);
        Assert.That(advertiser.Sent, Has.Count.EqualTo(1));
        Node refreshed = CreateNode(1, seq: 2);
        advertiser.Add(refreshed);
        await advertiser.Idle(token);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(advertiser.Sent[^1].Node, Is.SameAs(refreshed));
        Assert.That(advertiser.Sent[^1].Ticket, Is.Empty);
    }

    [Test]
    public async Task Attempt_budget_counts_clamped_waits_and_accepts_exact_boundary(CancellationToken token)
    {
        await using Advertiser advertiser = new([CreateNode(1)], request => Reply(request.Ticket switch
        {
            [] => new(false, [1], TimeSpan.FromSeconds(1349), []),
            [1] => new(false, [2], TimeSpan.FromMilliseconds(1), []),
            _ => new(false, [3], TimeSpan.FromMilliseconds(1), [])
        }));

        await advertiser.Idle(token);
        await advertiser.Advance(TimeSpan.FromSeconds(1349), token);
        await advertiser.Advance(TimeSpan.FromSeconds(1), token);
        await advertiser.Advance(TimeSpan.FromSeconds(1), token);
        Assert.That(advertiser.Sent.Select(r => r.Ticket), Is.EqualTo(new byte[][] { [], [1], [2] }));
    }

    [Test]
    public async Task Expiry_caps_the_lifetime_then_promotes_standby_before_refill(CancellationToken token)
    {
        Node[] nodes = Nodes(0, 11);
        await using Advertiser advertiser = new(nodes);
        await advertiser.Idle(token);
        await advertiser.Advance(TimeSpan.FromMinutes(14), token);
        Assert.That(advertiser.Sent, Has.Count.EqualTo(10));
        await advertiser.Advance(TimeSpan.FromMinutes(1), token);
        Assert.That(advertiser.Sent.Skip(10).Select(r => r.Node), Is.EqualTo(nodes[10..].Concat(nodes[..9])));
    }

    [Test]
    public async Task Newer_enr_rechecks_prefix_and_frees_the_old_slot_on_conflict(CancellationToken token)
    {
        int[] keys = Keys(0, 3);
        Node first = CreateNode(keys[0], "8.8.8.1");
        Node second = CreateNode(keys[1], "9.9.9.1");
        Node conflict = CreateNode(keys[2], "8.8.8.2");
        await using Advertiser advertiser = new([first, second, conflict]);
        await advertiser.Idle(token);
        Assert.That(advertiser.Sent.Select(r => r.Node), Is.EqualTo(new[] { first, second }));
        advertiser.Add(CreateNode(keys[0], "9.9.9.2", 2));
        await advertiser.Idle(token);
        advertiser.Add(conflict);
        await advertiser.Idle(token);
        Assert.That(advertiser.Sent[^1].Node, Is.SameAs(conflict));
    }

    private static Task<TopicRegistrationResult?> Reply(TopicRegistrationResult? result) => Task.FromResult(result);

    private sealed record Request(Node Node, int[] Distances, byte[] Ticket, CancellationToken Token);

    private sealed class Advertiser : IAsyncDisposable
    {
        private readonly IKademlia<PublicKey, Node> _table = Substitute.For<IKademlia<PublicKey, Node>>();
        private readonly Clock _clock = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        internal List<Request> Sent { get; } = [];

        internal Advertiser(Node[] initial) : this(initial, _ => Reply(Admitted)) { }

        internal Advertiser(Node[] initial, Func<Request, Task<TopicRegistrationResult?>> respond)
        {
            _table.IterateNodes().Returns(initial);
            IKademliaAdapter adapter = Substitute.For<IKademliaAdapter>();
            adapter.RegisterTopic(Arg.Any<Node>(), Topic, Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Request request = new(call.Arg<Node>(), call.Arg<ReadOnlyMemory<int>>().ToArray(),
                        call.Arg<ReadOnlyMemory<byte>>().ToArray(), call.Arg<CancellationToken>());
                    Sent.Add(request);
                    return respond(request);
                });
            TopicAdvertisement advertisement = new(_table, adapter, Topic, _clock, TestItem.PrivateKeys[0].PublicKey.Hash, LimboLogs.Instance);
            _loop = advertisement.RunAsync(_stop.Token);
        }

        internal void Remove(Node node) => _table.OnNodeRemoved += Raise.Event<EventHandler<Node>>(null, node);
        internal void Add(Node node) => _table.OnNodeAdded += Raise.Event<EventHandler<Node>>(null, node);
        internal ValueTask<TimeSpan> Idle(CancellationToken token) => _clock.Delays.Reader.ReadAsync(token);

        internal ValueTask<TimeSpan> Advance(TimeSpan by, CancellationToken token)
        {
            _clock.Advance(by);
            return Idle(token);
        }

        public async ValueTask DisposeAsync()
        {
            using (_stop)
            {
                await _stop.CancelAsync();
                try
                {
                    await _loop;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
            }
        }
    }

    // Each timer arm marks the point at which the scheduler has drained all immediately available work.
    private sealed class Clock : TimeProvider, ITimer
    {
        internal readonly Channel<TimeSpan> Delays = Channel.CreateUnbounded<TimeSpan>();
        private long _ticks;
        private TimerCallback? _callback;
        private object? _state;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            return this;
        }

        internal void Advance(TimeSpan by)
        {
            Interlocked.Add(ref _ticks, by.Ticks);
            _callback?.Invoke(_state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => Delays.Writer.TryWrite(dueTime);
        public void Dispose() => Delays.Writer.TryComplete();
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
