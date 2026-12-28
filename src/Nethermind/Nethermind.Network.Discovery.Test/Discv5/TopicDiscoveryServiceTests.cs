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
using Nethermind.Core.Test.Threading;
using Nethermind.Kademlia;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Discv5;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using static Nethermind.Network.Discovery.Test.Discv5.TopicTestNodes;

namespace Nethermind.Network.Discovery.Test.Discv5;

[CancelAfter(10_000)]
public class TopicDiscoveryServiceTests
{
    [Test]
    public void Eth_service_matches_go_ethereum_mainnet_vector()
    {
        Hash256 genesis = new("d4e56740f876aef8c010b86a40d5f56745a118d0906a34e69aec8c0db1cb8fa3");
        Assert.That(DiscoveryTopic.Eth(1, genesis).Id, Is.EqualTo(new Hash256("ad42f8e7258646d1800f22a878197efcbce43e797136fa817f410b4fd983ae42")));
    }

    [Test]
    public async Task Shutdown_waits_for_inflight_queries_but_not_for_a_paused_reader([Values] bool paused, CancellationToken token)
    {
        IKademlia<PublicKey, Node> table = Substitute.For<IKademlia<PublicKey, Node>>();
        table.IterateNodes().Returns([CreateNode(1)]);
        IKademliaAdapter adapter = Substitute.For<IKademliaAdapter>();
        TaskCompletionSource<TopicQueryResult?> reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.FindTopicNodes(Arg.Any<Node>(), Hash256.Zero, Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(reply.Task);
        using CancellationTokenSource stop = new();
        TopicDiscoveryService service = new(table, adapter, new DiscoveryConfig { DiscoveryVersion = DiscoveryVersion.V5 },
            new KademliaConfig<Node> { CurrentNodeId = CreateNode(0) }, TimeProvider.System, LimboLogs.Instance, stop.Token);
        await using IAsyncEnumerator<Node> reader = service.DiscoverAsync(Hash256.Zero, token).GetAsyncEnumerator(token);
        Task<bool> next = reader.MoveNextAsync().AsTask();
        if (paused)
        {
            reply.SetResult(new([CreateNode(2)], [], 1, true));
            Assert.That(await next.WaitAsync(token), Is.True);
        }

        await stop.CancelAsync();
        Task drained = service.WaitForCompletionAsync();
        bool completedAtStop = drained.IsCompleted;
        if (!paused)
        {
            reply.SetCanceled(stop.Token);
            Assert.That(async () => await next, Throws.InstanceOf<OperationCanceledException>());
        }
        await drained.WaitAsync(token);
        Assert.That(completedAtStop, Is.EqualTo(paused));
    }

    [TestCase(0, 0, 0, 0, 4)]
    [TestCase(1, 0, 0, 1, 3)]
    [TestCase(2, 1, 0, 2, 2)]
    [TestCase(3, 3, 0, 1, 2)]
    [TestCase(8, 1, 4, 4, 4)]
    [TestCase(16, 16, 4, 4, 3)]
    [TestCase(16, 16, 8, 4, 4)]
    [TestCase(16, 16, 2, 4, 1)]
    [TestCase(0, 0, 16, 4, 17)]
    public void Yield_changes_active_bucket_only_after_two_samples(int first, int second, int bucket, int initial, int expected)
    {
        TopicLookup.SearchBucket samples = new();
        int active = initial;
        Assert.That(samples.Sample(first, bucket, ref active), Is.False);
        samples.Sample(second, bucket, ref active);
        Assert.That(active, Is.EqualTo(expected));
    }

    [Test]
    public async Task Disabled_service_never_sends_or_enumerates_nodes(CancellationToken token)
    {
        IKademlia<PublicKey, Node> table = Substitute.For<IKademlia<PublicKey, Node>>();
        TopicDiscoveryService service = new(table, Substitute.For<IKademliaAdapter>(),
            new DiscoveryConfig { DiscoveryVersion = DiscoveryVersion.V5, EnableTopicDiscovery = false },
            new KademliaConfig<Node> { CurrentNodeId = CreateNode(0) }, TimeProvider.System, LimboLogs.Instance, token);
        await service.AdvertiseAsync(Hash256.Zero, token);
        await using IAsyncEnumerator<Node> lookup = service.DiscoverAsync(Hash256.Zero, token).GetAsyncEnumerator(token);
        Assert.That(await lookup.MoveNextAsync(), Is.False);
        table.DidNotReceive().IterateNodes();
    }

    [Test]
    public async Task Auxiliary_nodes_extend_the_search_but_are_not_results(CancellationToken token)
    {
        Node seed = Nodes(0, 1)[0];
        Node[] referrals = Nodes(1, 2);
        Node advertiser = Nodes(2, 1)[0];
        List<Node> queried = [];
        TopicLookup lookup = CreateLookup([seed, CreateNode(0)], new ManualTimeProvider(), (node, hints) =>
        {
            queried.Add(node);
            Assert.That(hints, Is.EqualTo(new[] { 256, 255 }));
            return node == seed ? new([], referrals, 0, true) : new([advertiser], [], 1, false);
        });

        await using IAsyncEnumerator<Node> stream = lookup.RunAsync(token).GetAsyncEnumerator(token);
        Assert.That(await stream.MoveNextAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stream.Current, Is.SameAs(advertiser));
            Assert.That(queried, Is.EqualTo(new[] { seed, referrals[0] }));
        }
    }

    [Test]
    public async Task Query_skips_a_candidate_whose_record_became_stale(CancellationToken token)
    {
        Node first = Nodes(0, 1)[0];
        Node stale = Nodes(1, 1)[0];
        List<Node> queried = [];
        TopicLookup lookup = CreateLookup([first, stale], new ManualTimeProvider(), (node, _) =>
        {
            queried.Add(node);
            stale.ObserveEnrSequence(2);
            return new([CreateNode(10)], [], 1, true);
        });
        await using IAsyncEnumerator<Node> stream = lookup.RunAsync(token).GetAsyncEnumerator(token);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(await stream.MoveNextAsync(), Is.True);
        Assert.That(queried, Is.EqualTo(new[] { first }));
    }

    [Test]
    public async Task Asked_spares_do_not_hide_unqueried_nodes_in_a_full_bucket(CancellationToken token)
    {
        Node[] candidates = Nodes(0, 9);
        Node advertiser = Nodes(1, 1)[0];
        ManualTimeProvider clock = new();
        List<Node> asked = [];
        TopicLookup lookup = CreateLookup(candidates, clock, (node, _) =>
        {
            asked.Add(node);
            return node == candidates[^1] ? new([advertiser], [], 1, true) : new([], [], 0, true);
        });
        await using IAsyncEnumerator<Node> stream = lookup.RunAsync(token).GetAsyncEnumerator(token);
        ValueTask<bool> next = stream.MoveNextAsync();
        await clock.TimerCreated.WaitAsync(token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asked, Is.EquivalentTo(candidates[..8]));
            Assert.That(clock.DueTime, Is.EqualTo(TimeSpan.FromSeconds(4)));
        }
        clock.AdvanceAndFireTimer(clock.DueTime);
        Assert.That(await next, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asked[8], Is.SameAs(candidates[8]));
            Assert.That(stream.Current, Is.SameAs(advertiser));
        }
    }

    [Test]
    public async Task Failed_spare_stays_excluded_for_a_lifetime_from_failure(CancellationToken token)
    {
        Node spare = Nodes(0, 1)[0];
        Node[] seeds = [spare, CreateNode(0)];
        ManualTimeProvider clock = new();
        int calls = 0;
        TopicLookup lookup = CreateLookup(seeds, clock, (node, _) =>
        {
            if (node == spare && ++calls > 1) return null;
            return new([CreateNode(calls + 10)], [], 1, true);
        });
        await using IAsyncEnumerator<Node> stream = lookup.RunAsync(token).GetAsyncEnumerator(token);
        Assert.That(await stream.MoveNextAsync(), Is.True);
        clock.Advance(TimeSpan.FromMinutes(14));
        ValueTask<bool> next = stream.MoveNextAsync();
        await clock.TimerCreated.WaitAsync(token);
        Assert.That(calls, Is.EqualTo(2));
        seeds[1] = Nodes(1, 1)[0];
        clock.AdvanceAndFireTimer(TimeSpan.FromMinutes(2));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(await next, Is.True);
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task Timeouts_release_previously_queued_results_after_mix_wait(CancellationToken token)
    {
        ManualTimeProvider clock = new();
        int calls = 0;
        TopicLookup lookup = CreateLookup(Nodes(0, 4), clock, (_, _) =>
        {
            if (++calls == 1) return new([CreateNode(10)], [], 1, true);
            clock.Advance(TimeSpan.FromSeconds(5));
            return null;
        });
        await using IAsyncEnumerator<Node> stream = lookup.RunAsync(token).GetAsyncEnumerator(token);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(await stream.MoveNextAsync(), Is.True);
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public void Ten_responders_with_the_same_advertiser_release_it_once()
    {
        ManualTimeProvider clock = new();
        TopicResults results = new(clock);
        Node advertiser = CreateNode(1);
        for (int i = 0; i < 10; i++) results.Enqueue([advertiser]);
        Assert.That(results.Release(false), Is.EqualTo(new[] { advertiser }));
    }

    [Test]
    public void Mixes_rounds_and_releases_the_highest_sequence_once()
    {
        Node a = CreateNode(1);
        Node newer = CreateNode(1, seq: 2);
        Node b = CreateNode(2);
        Node c = CreateNode(3);
        ManualTimeProvider clock = new();
        TopicResults results = new(clock);
        results.Enqueue([a, b]);
        results.Enqueue([newer, c]);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.That(results.Release(false), Is.Empty);
        clock.Advance(TimeSpan.FromSeconds(1));
        Node[] released = results.Release(false).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(released, Is.EqualTo(new[] { newer, b, c }));
            Assert.That(released[0], Is.SameAs(newer));
        }
    }

    [Test]
    public void Delivery_history_starts_when_the_reader_takes_each_result()
    {
        ManualTimeProvider clock = new();
        TopicResults results = new(clock);
        Node[] nodes = [CreateNode(1), CreateNode(2)];
        results.Enqueue(nodes);
        using (IEnumerator<Node> stream = results.Release(true).GetEnumerator())
        {
            Assert.That(stream.MoveNext(), Is.True);
            clock.Advance(TopicRegistrar.Lifetime);
            Assert.That(stream.MoveNext(), Is.True);
        }
        results.EndPass();
        results.Enqueue(nodes);
        Assert.That(results.Release(true), Is.EqualTo(new[] { nodes[0] }));
    }

    [Test]
    public void Allows_one_newer_record_across_passes_until_it_expires()
    {
        ManualTimeProvider clock = new();
        TopicResults results = new(clock);
        Node[] Pass(ulong sequence, int minute)
        {
            clock.Advance(TimeSpan.FromMinutes(minute) - clock.GetElapsedTime(0));
            results.Enqueue([CreateNode(1, seq: sequence)]);
            Node[] released = results.Release(true).ToArray();
            results.EndPass();
            return released;
        }

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(Pass(1, 0), Has.Length.EqualTo(1));
        Assert.That(Pass(1, 1), Is.Empty);
        Assert.That(Pass(2, 2), Has.Length.EqualTo(1));
        Assert.That(Pass(3, 16), Is.Empty);
        Assert.That(Pass(3, 17), Has.Length.EqualTo(1));
    }

    [TestCase("8.8.8.8", "::ffff:8.8.8.8", null, true)]
    [TestCase("8.8.8.8", "8.8.8.8", "fc00::1", false)]
    [TestCase("8.8.8.8", "8.8.8.8", "::", false)]
    [TestCase("8.8.8.8", "8.8.8.8", "::ffff:127.0.0.1", false)]
    [TestCase("8.8.8.8", "8.8.8.8", "2606:4700:4700::1111", true)]
    [TestCase("8.8.8.8", "2606:4700:4700::1111", "2606:4700:4700::1111", true)]
    [TestCase("8.8.8.8", "2606:4700:4700::1111", null, false)]
    public void Checks_source_family_and_other_address_but_ignores_udp_port(string ip, string source, string? ip6, bool accepted)
    {
        NodeRecord record = new();
        record.SetEntry(new IpEntry(IPAddress.Parse(ip)));
        if (ip6 is not null) record.SetEntry(new Ip6Entry(IPAddress.Parse(ip6)));
        Assert.That(TopicAddress.MatchesSource(record, IPAddress.Parse(source)), Is.EqualTo(accepted));
    }

    private static TopicLookup CreateLookup(Node[] seeds, TimeProvider clock, Func<Node, int[], TopicQueryResult?> reply)
    {
        IKademlia<PublicKey, Node> table = Substitute.For<IKademlia<PublicKey, Node>>();
        table.IterateNodes().Returns(seeds);
        IKademliaAdapter adapter = Substitute.For<IKademliaAdapter>();
        adapter.FindTopicNodes(Arg.Any<Node>(), Hash256.Zero, Arg.Any<ReadOnlyMemory<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(reply(call.Arg<Node>(), call.Arg<ReadOnlyMemory<int>>().ToArray())));
        return new TopicLookup(table, adapter, Hash256.Zero, clock, TestItem.PrivateKeys[0].PublicKey.Hash, LimboLogs.Instance);
    }
}
