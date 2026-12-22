// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Net;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Threading;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Enr;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv5;

public class TopicRegistrarTests
{
    private static readonly Hash256 Topic = TestItem.KeccakA;
    private static readonly ValueHash256 Alice = TestItem.KeccakB;
    private static readonly ValueHash256 Bob = TestItem.KeccakC;
    private static readonly ValueHash256 Carol = TestItem.KeccakD;
    private static readonly IPAddress PublicIp = IPAddress.Parse("8.8.8.8");

    private ManualTimeProvider _clock = null!;
    private TopicRegistrar _registrar = null!;

    [SetUp]
    public void SetUp()
    {
        _clock = new();
        _registrar = new(_clock);
    }

    [TearDown]
    public void TearDown() => _registrar.Dispose();

    [Test]
    public void Duplicate_does_not_replace_record_or_extend_advertisement()
    {
        NodeRecord original = Record();
        AssertAdmitted(_registrar.Register(Topic, Alice, original, []));
        _clock.Advance(TimeSpan.FromMilliseconds(899_999));
        _clock.JumpUtc(TimeSpan.FromDays(1));
        NodeRecord updated = Record();
        updated.EnrSequence++;
        AssertAdmitted(_registrar.Register(Topic, Alice, updated, []));
        Assert.That(Query(), Is.EqualTo(new[] { original }));

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.That(Query(), Is.Empty);
        AssertAdmitted(_registrar.Register(Topic, Alice, updated, []));
        Assert.That(Query(), Is.EqualTo(new[] { updated }));
    }

    [Test]
    public void Early_retry_returns_same_ticket_and_remaining_wait_even_below_one_second()
    {
        AssertAdmitted(Register(Alice));
        TopicRegistrar.Decision first = Register(Bob);
        Assert.That(first.WaitTimeMilliseconds, Is.EqualTo(45_453));
        _clock.Advance(TimeSpan.FromMilliseconds(45_452));
        TopicRegistrar.Decision early = Register(Bob, first.Ticket);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(early.Ticket, Is.EqualTo(first.Ticket));
            Assert.That(early.WaitTimeMilliseconds, Is.EqualTo(1));
            Assert.That(early.IsEarly, Is.True);
        }

        _clock.Advance(TimeSpan.FromMilliseconds(1));
        NodeRecord updated = Record("8.8.4.4");
        AssertAdmitted(_registrar.Register(Topic, Bob, updated, early.Ticket));
        Assert.That(Query(), Does.Contain(updated));
    }

    [TestCase(0, 15_761)]
    [TestCase(4_999, 10_762)]
    [TestCase(5_000, 15_761)]
    [TestCase(14_999, 15_761)]
    [TestCase(15_000, 61_214)]
    public void Competing_retry_credits_actual_scheduled_or_zero_wait_and_consumes_ticket_once(int delay, int expected)
    {
        AssertAdmitted(Register(Alice));
        TopicRegistrar.Decision first = Register(Bob);
        TopicRegistrar.Decision second = Register(Carol);
        _clock.Advance(TimeSpan.FromMilliseconds(first.WaitTimeMilliseconds));
        AssertAdmitted(Register(Bob, first.Ticket));
        _clock.Advance(TimeSpan.FromMilliseconds(delay));

        TopicRegistrar.Decision retry = Register(Carol, second.Ticket);
        TopicRegistrar.Decision replay = Register(Carol, second.Ticket);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(retry.WaitTimeMilliseconds, Is.EqualTo(expected));
            Assert.That(replay.WaitTimeMilliseconds, Is.EqualTo(61_214));
        }
        _clock.Advance(TimeSpan.FromMilliseconds(expected));
        AssertAdmitted(Register(Carol, retry.Ticket));
    }

    [Test]
    public void Ticket_binds_to_registrar_topic_and_sender_and_authenticates_the_wait()
    {
        using TopicRegistrar other = new(_clock);
        Hash256 anotherTopic = TestItem.KeccakE;
        AssertAdmitted(Register(Alice));
        AssertAdmitted(other.Register(Topic, Alice, Record(), []));
        AssertAdmitted(_registrar.Register(anotherTopic, Alice, Record(), []));
        AssertAdmitted(other.Register(anotherTopic, Alice, Record(), []));

        TopicRegistrar.Decision quote = Register(Bob);
        _clock.Advance(TimeSpan.FromMilliseconds(quote.WaitTimeMilliseconds));
        byte[] altered = quote.Ticket.ToArray();
        altered[0] ^= 1;
        TopicRegistrar.Decision tampered = Register(Bob, altered);
        TopicRegistrar.Decision wrongSender = Register(Carol, quote.Ticket);
        TopicRegistrar.Decision wrongTopic = _registrar.Register(anotherTopic, Bob, Record(), quote.Ticket);
        TopicRegistrar.Decision wrongRegistrar = other.Register(Topic, Bob, Record(), quote.Ticket);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tampered.Ticket, Is.Not.Empty);
            Assert.That(wrongSender.Ticket, Is.Not.Empty);
            Assert.That(wrongTopic.Ticket, Is.Not.Empty);
            Assert.That(wrongRegistrar.Ticket, Is.Not.Empty);
        }
        AssertAdmitted(Register(Bob, quote.Ticket));
    }

    [Test]
    public void Service_bound_decays_and_is_dropped_when_advertiser_leaves_all_services()
    {
        Hash256 other = TestItem.KeccakE;
        AssertAdmitted(Register(Alice));
        Assert.That(Register(Bob).WaitTimeMilliseconds, Is.EqualTo(45_453));
        _clock.Advance(TimeSpan.FromSeconds(1));
        AssertAdmitted(_registrar.Register(other, Alice, Record(), []));
        Assert.That(Register(Bob).WaitTimeMilliseconds, Is.EqualTo(44_453));
        _registrar.Remove(Alice);
        Assert.That(_registrar.Query(other, PublicIp), Is.Empty);
        AssertAdmitted(Register(Bob));
    }

    [TestCase("8.8.8.8", null)]
    [TestCase("8.8.8.8", "::ffff:8.8.8.8")]
    [TestCase(null, "::ffff:8.8.8.8")]
    [TestCase(null, "2606:4700:4700::1111")]
    public void Scores_prefixes_at_insertion_depth_and_drops_bound_with_last_matching_entry(string? ip, string? ip6)
    {
        NodeRecord record = Record(ip, ip6);
        for (int i = 0; i < 5; i++)
        {
            AssertAdmitted(_registrar.Register(TestItem.Keccaks[i], TestItem.ValueKeccaks[i], record, []));
        }

        // Of five insertions only the last three reached /1, and only the last reached /2.
        Assert.That(_registrar.Register(Topic, Bob, record, []).WaitTimeMilliseconds, Is.EqualTo(47_314));
        _clock.Advance(TimeSpan.FromSeconds(1));
        _registrar.Remove(TestItem.ValueKeccaks[2]);
        Assert.That(_registrar.Register(Topic, Bob, record, []).WaitTimeMilliseconds, Is.EqualTo(46_314));
        _registrar.Remove(TestItem.ValueKeccaks[4]);
        AssertAdmitted(_registrar.Register(Topic, Bob, record, []));
    }

    [Test]
    public void Dual_stack_uses_the_larger_score_and_lan_is_exempt()
    {
        for (int i = 0; i < 5; i++)
        {
            AssertAdmitted(_registrar.Register(TestItem.Keccaks[i], Alice, Record(null, "2606:4700:4700::1111"), []));
        }

        NodeRecord dual = Record("8.8.8.8", "2606:4700:4700::2222");
        Assert.That(_registrar.Register(Topic, Bob, dual, []).WaitTimeMilliseconds, Is.EqualTo(47_314));
        for (int i = 5; i < 11; i++)
        {
            AssertAdmitted(_registrar.Register(TestItem.Keccaks[i], Bob, Record("10.0.0.1"), []));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_registrar.Query(TestItem.Keccaks[5], PublicIp), Is.Empty);
            Assert.That(_registrar.Query(TestItem.Keccaks[5], IPAddress.Loopback), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void Full_cache_honors_the_wait_cap_without_evicting_any_advertisement()
    {
        // A public IP sharing the occupied prefixes of a large LAN population receives the 24-hour cap.
        NodeRecord lan = Record("192.168.1.1");
        for (int i = 0; i < 500; i++)
            AssertAdmitted(_registrar.Register(TestItem.KeccakFromNumber(i), Alice, lan, []));

        NodeRecord advertiser = Record("192.169.1.1");
        Hash256[] topics = Enumerable.Range(500, 1001).Select(TestItem.KeccakFromNumber).ToArray();
        TopicRegistrar.Decision[] quotes = topics.Select(topic => _registrar.Register(topic, Bob, advertiser, [])).ToArray();
        Assert.That(quotes.Select(q => q.WaitTimeMilliseconds), Is.All.EqualTo(86_400_000));
        _clock.Advance(TimeSpan.FromDays(1));
        for (int i = 0; i < 1_000; i++)
            AssertAdmitted(_registrar.Register(topics[i], Bob, advertiser, quotes[i].Ticket));

        TopicRegistrar.Decision full = _registrar.Register(topics[^1], Bob, advertiser, quotes[^1].Ticket);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(full.Ticket, Is.Not.Empty);
            Assert.That(full.WaitTimeMilliseconds, Is.EqualTo(900_000));
            Assert.That(_registrar.Query(topics[0], PublicIp), Does.Contain(advertiser));
            Assert.That(_registrar.Query(topics[^1], PublicIp), Is.Empty);
        }

        Assert.That(_registrar.Register(topics[^1], Bob, advertiser, []).WaitTimeMilliseconds, Is.EqualTo(86_400_000));
        _clock.Advance(TimeSpan.FromMinutes(15));
        AssertAdmitted(_registrar.Register(topics[^1], Bob, advertiser, full.Ticket));
    }

    [Test]
    public void Query_returns_at_most_sixteen_distinct_eligible_advertisements()
    {
        NodeRecord[] records = Enumerable.Range(1, 17).Select(i => Record($"10.0.0.{i}")).ToArray();
        byte[][] tickets = records.Select(_ => Array.Empty<byte>()).ToArray();
        int admitted = 0;
        while (admitted < records.Length)
        {
            long wait = 0;
            int previous = admitted;
            for (int i = admitted; i < records.Length; i++)
            {
                TopicRegistrar.Decision result = _registrar.Register(Topic, TestItem.ValueKeccaks[i], records[i], tickets[i]);
                tickets[i] = result.Ticket;
                if (result.Ticket.Length == 0)
                    admitted++;
                else
                    wait = result.WaitTimeMilliseconds;
            }
            Assert.That(admitted, Is.GreaterThan(previous));
            _clock.Advance(TimeSpan.FromMilliseconds(wait));
        }

        NodeRecord[] results = _registrar.Query(Topic, IPAddress.Loopback);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Has.Length.EqualTo(16));
            Assert.That(results, Is.Unique);
            Assert.That(results, Is.SubsetOf(records));
            Assert.That(Query(), Is.Empty);
        }
    }

    private TopicRegistrar.Decision Register(ValueHash256 id, ReadOnlySpan<byte> ticket = default)
        => _registrar.Register(Topic, id, Record(), ticket);

    private NodeRecord[] Query() => _registrar.Query(Topic, PublicIp);

    private static void AssertAdmitted(TopicRegistrar.Decision result)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ticket, Is.Empty);
            Assert.That(result.WaitTimeMilliseconds, Is.EqualTo(900_000));
            Assert.That(result.IsEarly, Is.False);
        }
    }

    private static NodeRecord Record(string? ip = "8.8.8.8", string? ip6 = null)
    {
        NodeRecord record = new();
        if (ip is not null) record.SetEntry(new IpEntry(IPAddress.Parse(ip)));
        if (ip6 is not null) record.SetEntry(new Ip6Entry(IPAddress.Parse(ip6)));
        return record;
    }
}
