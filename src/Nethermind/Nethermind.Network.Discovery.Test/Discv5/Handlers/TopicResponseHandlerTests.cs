// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Net;
using System.Threading;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Network.Discovery.Discv5.Kademlia;
using Nethermind.Network.Discovery.Discv5.Kademlia.Handlers;
using Nethermind.Network.Discovery.Discv5.Messages;
using Nethermind.Network.Enr;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Network.Discovery.Test.Discv5.Handlers;

public class TopicResponseHandlerTests
{
    [Test]
    public void First_total_applies_in_either_arrival_order([Values] bool registration, [Values] bool auxiliaryFirst)
    {
        TopicResponseHandler handler = CreateHandler(registration);
        NodeRecord auxiliary = Record(TestItem.PrivateKeyB);
        NodeRecord advertiser = Record(TestItem.PrivateKeyC);
        int primaryTotal = auxiliaryFirst ? 255 : 2;
        using Discv5Message primary = registration
            ? new RegConfirmationMsg([1], primaryTotal, ReadOnlyMemory<byte>.Empty, 900_000)
            : new TopicNodesMsg([1], primaryTotal, [advertiser]);
        using NodesMsg nodes = new([1], auxiliaryFirst ? 2 : 255, [auxiliary]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Handle(auxiliaryFirst ? nodes : primary), Is.True);
            Assert.That(handler.Task.IsCompleted, Is.False);
            Assert.That(handler.Handle(auxiliaryFirst ? primary : nodes), Is.True);
            Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(handler.Handle(nodes), Is.False);
        }

        if (registration)
        {
            TopicRegistrationResult result = RequireRegistration(handler);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.IsAdmitted, Is.True);
                Assert.That(result.WaitTime, Is.EqualTo(TimeSpan.FromMinutes(15)));
                Assert.That(result.AuxiliaryNodes.Select(n => n.Enr), Is.EqualTo(new[] { auxiliary }));
            }
        }
        else
        {
            TopicQueryResult result = RequireQuery(handler);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.IsComplete, Is.True);
                Assert.That(result.Advertisers.Select(n => n.Enr), Is.EqualTo(new[] { advertiser }));
                Assert.That(result.AuxiliaryNodes.Select(n => n.Enr), Is.EqualTo(new[] { auxiliary }));
            }
        }
    }

    [Test]
    public void Empty_ticket_and_zero_wait_is_a_rejection()
    {
        TopicResponseHandler handler = CreateHandler(registration: true);
        using RegConfirmationMsg rejection = new([1], 1, ReadOnlyMemory<byte>.Empty, 0);
        handler.Handle(rejection);

        Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
        TopicRegistrationResult result = RequireRegistration(handler);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsAdmitted, Is.False);
            Assert.That(result.Ticket, Is.Empty);
            Assert.That(result.WaitTime, Is.EqualTo(TimeSpan.Zero));
        }
    }

    [Test]
    public void Timeout_after_confirmation_keeps_first_ticket_and_saturates_wait()
    {
        TopicResponseHandler handler = CreateHandler(registration: true);
        byte[] ticket = [1, 2, 3];
        using RegConfirmationMsg confirmation = new([1], 3, ticket, long.MaxValue);
        using RegConfirmationMsg duplicate = new([1], 1, ReadOnlyMemory<byte>.Empty, 1000);
        handler.Handle(confirmation);
        ticket[0] = 4;
        handler.Handle(duplicate);
        Assert.That(handler.Task.IsCompleted, Is.False);
        handler.Stop();

        Assert.That(handler.Handle(duplicate), Is.False);
        TopicRegistrationResult result = RequireRegistration(handler);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsAdmitted, Is.False);
            Assert.That(result.Ticket, Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(result.WaitTime, Is.EqualTo(TimeSpan.MaxValue));
        }
    }

    [Test]
    public void Registration_needs_confirmation_by_eighth_packet([Values(1, 255)] int total, [Values] bool confirmed)
    {
        TopicResponseHandler handler = CreateHandler(registration: true);
        using NodesMsg nodes = new([1], total, [Record(TestItem.PrivateKeyB)]);
        using RegConfirmationMsg confirmation = new([1], 255, ReadOnlyMemory<byte>.Empty, 123);
        for (int i = 0; i < 7; i++) handler.Handle(nodes);

        Assert.That(handler.Task.IsCompleted, Is.False);
        handler.Handle(confirmed ? confirmation : nodes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(handler.Handle(confirmation), Is.False);
        }
        if (confirmed)
        {
            Assert.That(RequireRegistration(handler).IsAdmitted, Is.True);
        }
        else
        {
            Assert.That(handler.GetRegistration(), Is.Null);
        }
    }

    [Test]
    public void Query_packet_limit_distinguishes_complete_partial_and_failed_replies([Values(24, 25)] int total, [Values] bool hasRecord)
    {
        TopicResponseHandler handler = CreateHandler();
        using NodesMsg nodes = new([1], total, hasRecord ? [Record(TestItem.PrivateKeyB)] : []);
        for (int i = 0; i < 23; i++) handler.Handle(nodes);

        Assert.That(handler.Task.IsCompleted, Is.False);
        handler.Handle(nodes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(handler.Handle(nodes), Is.False);
        }
        if (total > 24 && !hasRecord)
        {
            Assert.That(handler.GetQuery(), Is.Null);
            return;
        }

        TopicQueryResult result = RequireQuery(handler);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsComplete, Is.EqualTo(total == 24));
            Assert.That(result.Advertisers, Is.Empty);
            Assert.That(result.AdvertisementCount, Is.Zero);
            Assert.That(result.AuxiliaryNodes.Select(n => n.Id), Is.EqualTo(hasRecord ? new[] { TestItem.PublicKeyB } : Array.Empty<PublicKey>()));
        }
    }

    [Test]
    public void Timeout_needs_at_least_one_valid_record_for_partial_reply([Values] bool auxiliary, [Values] bool valid)
    {
        TopicResponseHandler handler = CreateHandler();
        NodeRecord record = Record(TestItem.PrivateKeyB, valid ? "127.0.0.1" : "192.0.2.1");
        using Discv5Message message = auxiliary ? new NodesMsg([1], 2, [record]) : new TopicNodesMsg([1], 2, [record]);
        handler.Handle(message);
        handler.Stop();

        Assert.That(handler.Handle(message), Is.False);
        if (!valid)
        {
            Assert.That(handler.GetQuery(), Is.Null);
            return;
        }

        TopicQueryResult result = RequireQuery(handler);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsComplete, Is.False);
            Assert.That(result.AdvertisementCount, Is.EqualTo(auxiliary ? 0 : 1));
            Assert.That((auxiliary ? result.AuxiliaryNodes : result.Advertisers).Select(n => n.Enr), Is.EqualTo(new[] { record }));
        }
    }

    [Test]
    public void Query_counts_distinct_valid_records_before_capability_and_self_filtering()
    {
        TopicResponseHandler handler = CreateHandler();
        NodeRecord advertiser = Record(TestItem.PrivateKeyB);
        NodeRecord noCapability = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyC);
        NodeRecord self = Record(TestItem.PrivateKeyD);
        NodeRecord unsupported = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyE, configureExtras: enr => enr.SetEntry(new TopicDiscoveryEntry(new byte[] { 2 })));
        NodeRecord noUdp = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyF, udpPort: null, configureExtras: enr => enr.SetEntry(TopicDiscoveryEntry.Current));
        using TopicNodesMsg first = new([1], 3, [advertiser, noCapability, self]);
        using TopicNodesMsg second = new([1], 3, [Record(TestItem.PrivateKeyB, "1.1.1.1"), unsupported, noUdp]);
        using NodesMsg auxiliary = new([1], 3, [advertiser, advertiser, self]);
        handler.Handle(first);
        handler.Handle(second);
        handler.Handle(auxiliary);

        Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
        TopicQueryResult result = RequireQuery(handler);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.AdvertisementCount, Is.EqualTo(4));
            Assert.That(result.Advertisers.Select(n => n.Enr), Is.EqualTo(new[] { advertiser }));
            Assert.That(result.AuxiliaryNodes.Select(n => n.Enr), Is.EqualTo(new[] { advertiser }));
        }
    }

    [Test]
    public void Invalid_signatures_are_skipped_individually_in_both_lists()
    {
        TopicResponseHandler handler = CreateHandler();
        NodeRecord valid = Record(TestItem.PrivateKeyB);
        NodeRecord invalid = Record(TestItem.PrivateKeyC);
        invalid.Signature = valid.Signature;
        using TopicNodesMsg advertisers = new([1], 2, [invalid, valid]);
        using NodesMsg auxiliary = new([1], 2, [invalid, valid]);

        handler.Handle(advertisers);
        handler.Handle(auxiliary);

        TopicQueryResult result = RequireQuery(handler);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.AdvertisementCount, Is.EqualTo(1));
        Assert.That(result.Advertisers.Select(n => n.Enr), Is.EqualTo(new[] { valid }));
        Assert.That(result.AuxiliaryNodes.Select(n => n.Enr), Is.EqualTo(new[] { valid }));
    }

    [Test]
    public void Advertisers_prefer_the_address_family_with_tcp([Values] bool ipv6)
    {
        TopicResponseHandler handler = CreateHandler();
        IPAddress v4 = IPAddress.Parse("8.8.8.8");
        IPAddress v6 = IPAddress.Parse("2606:4700:4700::1111");
        NodeRecord record = TestEnrBuilder.BuildSigned(TestItem.PrivateKeyB, v4, tcpPort: ipv6 ? null : 30303, configureExtras: enr =>
        {
            enr.SetEntry(TopicDiscoveryEntry.Current);
            enr.SetEntry(new Ip6Entry(v6));
            enr.SetEntry(new Udp6Entry(30305));
            if (ipv6) enr.SetEntry(new Tcp6Entry(30306));
        });
        using TopicNodesMsg advertisers = new([1], 1, [record]);

        handler.Handle(advertisers);

        Assert.That(RequireQuery(handler).Advertisers.Single().DiscoveryAddress.Address, Is.EqualTo(ipv6 ? v6 : v4));
    }

    [Test]
    public void Query_limits_advertisers_and_auxiliary_records_independently()
    {
        TopicResponseHandler handler = CreateHandler();
        NodeRecord[] records = TestItem.PrivateKeys.Take(17).Select(key => Record(key)).ToArray();
        using NodesMsg auxiliary = new([1], 3, records[..9]);
        using TopicNodesMsg first = new([1], 3, records[..16]);
        using TopicNodesMsg last = new([1], 3, records[16..]);
        handler.Handle(auxiliary);
        handler.Handle(first);
        Assert.That(handler.Task.IsCompleted, Is.False);
        handler.Handle(last);

        Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
        TopicQueryResult result = RequireQuery(handler);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.AdvertisementCount, Is.EqualTo(16));
            Assert.That(result.Advertisers.Select(n => n.Enr), Is.EqualTo(records[..16]));
            Assert.That(result.AuxiliaryNodes.Select(n => n.Enr), Is.EqualTo(records[..8]));
        }
    }

    [TestCase("::ffff:10.0.0.1", "192.168.1.1", true)]
    [TestCase("8.8.8.8", "192.168.1.1", false)]
    [TestCase("10.0.0.1", "127.0.0.1", false)]
    [TestCase("127.0.0.1", "127.0.0.1", true)]
    [TestCase("10.0.0.1", "192.168.1.1", true)]
    [TestCase("127.0.0.1", "192.0.2.1", false)]
    [TestCase("8.8.8.8", "2606:4700:4700::1111", true)]
    [TestCase("8.8.8.8", "fc00::1", false)]
    public void Relay_checks_apply_to_both_record_lists(string registrar, string address, bool accepted)
    {
        TopicResponseHandler handler = CreateHandler(registrar: registrar);
        NodeRecord record = Record(TestItem.PrivateKeyB, address);
        using TopicNodesMsg advertisers = new([1], 2, [record]);
        using NodesMsg auxiliary = new([1], 2, [record]);
        handler.Handle(advertisers);
        handler.Handle(auxiliary);

        Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
        TopicQueryResult result = RequireQuery(handler);
        NodeRecord[] expected = accepted ? [record] : [];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.AdvertisementCount, Is.EqualTo(expected.Length));
            Assert.That(result.Advertisers.Select(n => n.Enr), Is.EqualTo(expected));
            Assert.That(result.AuxiliaryNodes.Select(n => n.Enr), Is.EqualTo(expected));
        }
    }

    [Test]
    public void Unexpected_responses_count_against_packet_limit_without_completing_a_reply([Values] bool registration)
    {
        TopicResponseHandler handler = CreateHandler(registration);
        using TalkRespMsg unexpected = new([1], ReadOnlyMemory<byte>.Empty);
        int limit = registration ? 8 : 24;
        for (int i = 1; i < limit; i++) handler.Handle(unexpected);
        Assert.That(handler.Task.IsCompleted, Is.False);
        handler.Handle(unexpected);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
        Assert.That(handler.GetRegistration(), Is.Null);
        Assert.That(handler.GetQuery(), Is.Null);
    }

    [Test]
    public void Challenge_and_each_nonfinal_response_restart_the_timeout()
    {
        TopicResponseHandler handler = CreateHandler();
        TimeProvider clock = Substitute.For<TimeProvider>();
        ITimer timer = Substitute.For<ITimer>();
        clock.CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>()).Returns(timer);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(1), clock);
        handler.Start(timeout);
        handler.OnChallenge();
        using RegConfirmationMsg unexpected = new([1], 1, ReadOnlyMemory<byte>.Empty, 1000);
        using NodesMsg nodes = new([1], 3, []);

        Assert.That(handler.Handle(unexpected), Is.True);
        handler.Handle(nodes);
        handler.Handle(nodes);
        handler.Handle(nodes);
        Assert.That(handler.Task.IsCompletedSuccessfully, Is.True);
        handler.Stop();
        handler.OnChallenge();
        timer.Received(4).Change(TimeSpan.FromMilliseconds(700), Timeout.InfiniteTimeSpan);
    }

    private static TopicRegistrationResult RequireRegistration(TopicResponseHandler handler)
        => handler.GetRegistration() ?? throw new AssertionException("Expected a registration confirmation.");

    private static TopicQueryResult RequireQuery(TopicResponseHandler handler)
        => handler.GetQuery() ?? throw new AssertionException("Expected a query reply.");

    private static TopicResponseHandler CreateHandler(bool registration = false, string registrar = "127.0.0.1")
        => new(registration ? MessageType.RegConfirmation : MessageType.TopicNodes,
            new Node(TestItem.PublicKeyA, registrar, 30303), IPAddress.IPv6Any, TestItem.PublicKeyD.Hash.ValueHash256,
            PeerAddressPermissions.All, new NodeRecordSigner(new Ecdsa()));

    private static NodeRecord Record(PrivateKey key, string ip = "127.0.0.1")
        => TestEnrBuilder.BuildSigned(key, IPAddress.Parse(ip), configureExtras: enr => enr.SetEntry(TopicDiscoveryEntry.Current));
}
