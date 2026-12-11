// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Evm;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Filters;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.Logging;
using Nethermind.Specs;
using NSubstitute;
using NUnit.Framework;
using LogsFilter = Nethermind.JsonRpc.Modules.Eth.Filter;

namespace Nethermind.JsonRpc.Test.Modules;

[Parallelizable(ParallelScope.All)]
public class ReceiptsEventPayloadCacheTests
{
    private const int LogsPerReceipt = 2;
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(10);

    private static IEnumerable<string?[]> SubscriptionsThatCannotShare()
    {
        yield return ["1"];
        yield return [null];
        yield return ["1", "2"];
        yield return ["1", "2", "3"];
    }

    [TestCaseSource(nameof(SubscriptionsThatCannotShare))]
    public void ForEvent_without_a_possible_reuse_gives_no_shared_payloads(string?[] filterKeys)
    {
        ReceiptsEventPayloadCache<string> cache = new(static _ => 1);
        ReceiptsEventArgs e = CreateEvent(removed: false, logIndexPerReceipt: false);
        ReceiptsEventPayloadCache<string>.Membership[] members = [.. filterKeys.Select(cache.Join)];

        foreach (ReceiptsEventPayloadCache<string>.Membership member in members)
        {
            EventPayloads payloads = member.ForEvent(e);
            Assert.That(payloads.Stores || payloads.TryGet(0, out _), Is.False);
        }
    }

    [TestCase("1", "1", true, TestName = "Same filter")]
    [TestCase(null, null, true, TestName = "Both unfiltered")]
    [TestCase("1", null, false, TestName = "Filtered and unfiltered")]
    public void ForEvent_with_a_possible_reuse_shares_one_payload(string? storingKey, string? otherKey, bool otherStores)
    {
        ReceiptsEventPayloadCache<string> cache = new(static _ => 1);
        ReceiptsEventArgs e = CreateEvent(removed: false, logIndexPerReceipt: false);
        using ReceiptsEventPayloadCache<string>.Membership storing = cache.Join(storingKey);
        using ReceiptsEventPayloadCache<string>.Membership other = cache.Join(otherKey);

        EventPayloads stored = storing.ForEvent(e);
        Assert.That(stored.Stores, Is.True);
        SerializedJson payload = stored.Store(0, "payload");

        EventPayloads read = other.ForEvent(e);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(read.Stores, Is.EqualTo(otherStores));
            Assert.That(read.TryGet(0, out SerializedJson shared), Is.True);
            Assert.That(shared.Utf8Json, Is.SameAs(payload.Utf8Json));
        }
    }

    [Test]
    public void ForEvent_after_the_other_subscription_with_the_same_filter_left_gives_no_shared_payloads()
    {
        ReceiptsEventPayloadCache<string> cache = new(static _ => 1);
        ReceiptsEventArgs e = CreateEvent(removed: false, logIndexPerReceipt: false);
        using ReceiptsEventPayloadCache<string>.Membership staying = cache.Join("1");
        ReceiptsEventPayloadCache<string>.Membership leaving = cache.Join("1");

        leaving.Dispose();
        leaving.Dispose();

        Assert.That(staying.ForEvent(e).Stores, Is.False);

        using ReceiptsEventPayloadCache<string>.Membership joining = cache.Join("1");
        Assert.That(staying.ForEvent(e).Stores, Is.True, "a membership disposed twice leaves once");
    }

    [Test]
    public void Store_of_an_already_stored_payload_returns_the_stored_one()
    {
        ReceiptsEventPayloadCache<string> cache = new(static _ => 1);
        ReceiptsEventArgs e = CreateEvent(removed: false, logIndexPerReceipt: false);
        using ReceiptsEventPayloadCache<string>.Membership first = cache.Join("1");
        using ReceiptsEventPayloadCache<string>.Membership second = cache.Join("1");

        byte[] stored = first.ForEvent(e).Store(0, "payload").Utf8Json;

        Assert.That(second.ForEvent(e).Store(0, "other").Utf8Json, Is.SameAs(stored));
    }

    [Test]
    public void Filtered_logs_subscriber_stores_each_log_at_its_position_in_the_block_only_next_to_one_accepting_every_log([Values] bool wildcardTopic)
    {
        ReceiptsEventArgs e = CreateEvent(removed: false, logIndexPerReceipt: false);
        using Fixture fixture = new();
        // A filter without topic positions accepts every log, so it counts as unfiltered and makes the others store.
        // A wildcard topic rejects logs without topics, so it does not.
        (CollectingClient anyTopic, _) = fixture.SubscribeToLogs((Address[]?)null, ExpectedLogs(e, null).Count, topics: wildcardTopic ? [null] : []);
        // Address C's only log is at position 3; the bloom of the first receipt does not match C.
        (CollectingClient client, _) = fixture.SubscribeToLogs(TestItem.AddressC, 1);

        fixture.Monitor.Raise(e);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
            Assert.That(anyTopic.Received.Wait(DeliveryTimeout), Is.True);
        }

        using ReceiptsEventPayloadCache<LogsFilter>.Membership unfiltered = fixture.LogPayloads.Join(null);
        EventPayloads payloads = unfiltered.ForEvent(e);
        Assert.That(Enumerable.Range(0, 4).Where(position => payloads.TryGet(position, out _)), Is.EqualTo(wildcardTopic ? Array.Empty<int>() : [3]));
    }

    [Test]
    public void Logs_subscribers_of_one_factory_each_receive_their_own_logs_as_a_lone_subscriber_would([Values] bool removed, [Values] bool logIndexPerReceipt, [Values] bool afterEmptyBlock)
    {
        ReceiptsEventArgs e = CreateEvent(removed, logIndexPerReceipt);
        using Fixture fixture = new();

        // Two subscribers share address A's logs and two unfiltered ones share all of them.
        Address?[] filters = [TestItem.AddressA, TestItem.AddressA, null, null, TestItem.AddressB];
        (CollectingClient Client, Subscription Subscription)[] subscribers = [.. filters.Select(address =>
            fixture.SubscribeToLogs(address, ExpectedLogs(e, address).Count))];

        if (afterEmptyBlock) fixture.Monitor.Raise(new ReceiptsEventArgs(Build.A.BlockHeader.WithNumber(6).TestObject, [], removed, logIndexPerReceipt));
        fixture.Monitor.Raise(e);

        for (int i = 0; i < filters.Length; i++)
        {
            (CollectingClient client, Subscription subscription) = subscribers[i];
#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
            Assert.That(client.Received.Wait(DeliveryTimeout), Is.True, "every log the filter accepts is published");
#pragma warning restore NUnit2045
            Assert.That(client.Messages, Is.EqualTo(ExpectedLogMessages(e, subscription.Id, filters[i])), "byte for byte what a subscriber serializing its own logs sends");
        }
    }

    [Test]
    public void Logs_subscriber_publishes_each_accepted_log_from_the_first_one_found_while_queuing([Values] bool removed, [Values] bool logIndexPerReceipt)
    {
        ReceiptsEventArgs e = CreateScanEvent(removed, logIndexPerReceipt);
        using Fixture fixture = new();
        (CollectingClient client, Subscription subscription) = fixture.SubscribeToLogs(TestItem.AddressC, 3);

        fixture.Monitor.Raise(e);

#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
        Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
#pragma warning restore NUnit2045
        using (Assert.EnterMultipleScope())
        {
            Assert.That(client.Messages, Is.EqualTo(ExpectedLogMessages(e, subscription.Id, TestItem.AddressC)));
            Assert.That(client.Messages.Select(static m => JsonDocument.Parse(m).RootElement.GetProperty("params").GetProperty("result").GetProperty("logIndex").GetString()),
                Is.EqualTo(logIndexPerReceipt ? new[] { "0x1", "0x3", "0x1" } : ["0x4", "0x6", "0x8"]));
        }
    }

    [Test]
    public void Logs_subscribers_sharing_payloads_with_different_first_logs_each_publish_their_own([Values] bool removed, [Values] bool logIndexPerReceipt)
    {
        ReceiptsEventArgs e = CreateScanEvent(removed, logIndexPerReceipt);
        using Fixture fixture = new();
        // The unfiltered subscribers start at position 0 and the address C ones at position 4, sharing the payloads of 4, 6 and 8.
        Address?[] filters = [TestItem.AddressC, null, TestItem.AddressC, null, TestItem.AddressB];
        (CollectingClient Client, Subscription Subscription)[] subscribers = [.. filters.Select(address =>
            fixture.SubscribeToLogs(address, ExpectedLogs(e, address).Count))];

        fixture.Monitor.Raise(e);

        for (int i = 0; i < filters.Length; i++)
        {
            (CollectingClient client, Subscription subscription) = subscribers[i];
#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
            Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
#pragma warning restore NUnit2045
            Assert.That(client.Messages, Is.EqualTo(ExpectedLogMessages(e, subscription.Id, filters[i])));
        }
    }

    [Test]
    public void Subscribers_with_overlapping_hash_filters_receive_exactly_their_matching_receipts([Values] bool logIndexPerReceipt, [Values] bool withUnfiltered)
    {
        ReceiptsEventArgs e = CreateEvent(removed: false, logIndexPerReceipt);
        using Fixture fixture = new();

        List<Hash256[]?> filters = [[TestItem.KeccakD], [TestItem.KeccakD, TestItem.KeccakC], []];
        if (withUnfiltered) filters.AddRange([null, null]);
        (CollectingClient Client, Subscription Subscription)[] subscribers = [.. filters.Select(hashes =>
            fixture.SubscribeToReceipts(hashes, ExpectedReceipts(e, hashes).Count > 0 ? 1 : 0))];

        fixture.Monitor.Raise(e);

        for (int i = 0; i < filters.Count; i++)
        {
            (CollectingClient client, Subscription subscription) = subscribers[i];
            if (client.ExpectedMessages > 0) Assert.That(client.Received.Wait(DeliveryTimeout), Is.True, "every receipt the filter accepts is published");
            Assert.That(client.Messages, Is.EqualTo(ExpectedReceiptMessages(e, subscription.Id, filters[i])), "byte for byte what a subscriber serializing its own receipts sends");
        }
    }

    [TestCase(true, false, true, TestName = "Logs: same address")]
    [TestCase(true, true, true, TestName = "Logs: same addresses in another order")]
    [TestCase(true, false, false, TestName = "Logs: different addresses")]
    [TestCase(false, false, true, TestName = "Receipts: same hashes")]
    [TestCase(false, true, true, TestName = "Receipts: same hashes in another order")]
    [TestCase(false, false, false, TestName = "Receipts: different hashes")]
    public void Subscribers_share_payloads_only_when_their_filters_match(bool logs, bool reordered, bool sameFilter)
    {
        ReceiptsEventArgs e = CreateEvent(removed: false, logIndexPerReceipt: false);
        using Fixture fixture = new();
        // Address A and C's logs are at positions 0, 2 and 3; the receipts of transactions C and D are one notification.
        int expected = logs ? 3 : 1;
        (CollectingClient client, _) = logs
            ? fixture.SubscribeToLogs([TestItem.AddressA, TestItem.AddressC], expected)
            : fixture.SubscribeToReceipts([TestItem.KeccakC, TestItem.KeccakD], expected);
        Address[] otherAddresses = sameFilter ? (reordered ? [TestItem.AddressC, TestItem.AddressA] : [TestItem.AddressA, TestItem.AddressC]) : [TestItem.AddressB];
        Hash256[] otherHashes = sameFilter ? (reordered ? [TestItem.KeccakD, TestItem.KeccakC] : [TestItem.KeccakC, TestItem.KeccakD]) : [TestItem.KeccakE];
        (CollectingClient other, _) = logs
            ? fixture.SubscribeToLogs(otherAddresses, sameFilter ? expected : 1)
            : fixture.SubscribeToReceipts(otherHashes, sameFilter ? expected : 0);

        fixture.Monitor.Raise(e);
        Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
        if (other.ExpectedMessages > 0) Assert.That(other.Received.Wait(DeliveryTimeout), Is.True);

        // An unfiltered subscriber joining now only reads what the others stored for the event.
        Assert.That(logs ? IsStoredForLateReader(fixture.LogPayloads, e) : IsStoredForLateReader(fixture.ReceiptPayloads, e), Is.EqualTo(sameFilter));
    }

    private static IEnumerable<TestCaseData> LogsFilterKeys()
    {
        Hash256[]?[] topics = [[TestItem.KeccakA], null, [TestItem.KeccakB, TestItem.KeccakC]];
        yield return new TestCaseData(BlockParameter.Latest, new[] { TestItem.AddressB, TestItem.AddressA }, topics, true).SetName("Same addresses in another order");
        yield return new TestCaseData(BlockParameter.Latest, new[] { TestItem.AddressA }, topics, false).SetName("Fewer addresses");
        yield return new TestCaseData(BlockParameter.Latest, null, topics, false).SetName("Any address");
        yield return new TestCaseData(BlockParameter.Latest, new[] { TestItem.AddressA, TestItem.AddressB }, new Hash256[]?[] { [TestItem.KeccakA], [TestItem.KeccakD], [TestItem.KeccakB, TestItem.KeccakC] }, false).SetName("A specific topic for any");
        yield return new TestCaseData(BlockParameter.Latest, new[] { TestItem.AddressA, TestItem.AddressB }, new Hash256[]?[] { [TestItem.KeccakA], null, [TestItem.KeccakB] }, false).SetName("Fewer topic alternatives");
        yield return new TestCaseData(BlockParameter.Latest, new[] { TestItem.AddressA, TestItem.AddressB }, new Hash256[]?[] { [TestItem.KeccakA], null }, false).SetName("Fewer topic positions");
        yield return new TestCaseData(new BlockParameter(5), new[] { TestItem.AddressA, TestItem.AddressB }, topics, false).SetName("Another block range");
    }

    [TestCaseSource(nameof(LogsFilterKeys))]
    public void Logs_filter_keys_are_equal_only_for_filters_accepting_the_same_logs(BlockParameter toBlock, Address[]? addresses, Hash256[]?[] topics, bool equal)
    {
        LogsFilter key = LogsKey(BlockParameter.Latest, [TestItem.AddressA, TestItem.AddressB], [[TestItem.KeccakA], null, [TestItem.KeccakB, TestItem.KeccakC]]);
        LogsFilter other = LogsKey(toBlock, addresses, topics);

        Assert.That(LogsSubscription.FilterComparer.Instance.Equals(key, other), Is.EqualTo(equal));
        if (equal) Assert.That(LogsSubscription.FilterComparer.Instance.GetHashCode(key), Is.EqualTo(LogsSubscription.FilterComparer.Instance.GetHashCode(other)));
    }

    [Test]
    public void Removing_a_filter_preserves_other_filters_indexed_by_the_same_key([Values("address", "topic", "hash")] string key, [Values] bool removeFirst)
    {
        using Fixture fixture = new();
        ReceiptsEventArgs e = CreateEvent(removed: false, logIndexPerReceipt: false);
        Hash256[] hashes = [TestItem.KeccakC];
        Hash256[] overlapping = [TestItem.KeccakC, TestItem.KeccakD];
        int count = ExpectedLogs(e, TestItem.AddressA).Count;
        bool logs = key != "hash";
        (CollectingClient, Subscription) first = key switch
        {
            "address" => fixture.SubscribeToLogs(TestItem.AddressA, count),
            "topic" => fixture.SubscribeToLogs(null, count, [[TestItem.KeccakA]]),
            _ => fixture.SubscribeToReceipts(hashes, 1)
        };
        (CollectingClient, Subscription) second = logs
            ? fixture.SubscribeToLogs(key == "address" ? [TestItem.AddressA] : [TestItem.AddressA, TestItem.AddressD], count, [[TestItem.KeccakA]])
            : fixture.SubscribeToReceipts(overlapping, 1);
        if (logs) fixture.SubscribeToLogs(TestItem.AddressD, 0); // Keep indexed dispatch active after removal.

        (CollectingClient client, Subscription kept) = removeFirst ? second : first;
        (CollectingClient removed, Subscription leaving) = removeFirst ? first : second;
        leaving.Dispose();
        fixture.Monitor.Raise(e);

        Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed.Messages, Is.Empty);
            Assert.That(client.Messages, Is.EqualTo(logs ? ExpectedLogMessages(e, kept.Id, TestItem.AddressA)
                : ExpectedReceiptMessages(e, kept.Id, removeFirst ? overlapping : hashes)));
        }
    }

    [Test]
    public void Replacing_members_of_a_shared_filter_keeps_earlier_snapshots_intact()
    {
        SubscriptionGroups<string, object> groups = new(StringComparer.OrdinalIgnoreCase);
        object first = new(), second = new(), third = new();
        groups.Update("one", first, added: true);
        groups.Update("ONE", second, added: true);
        groups.Update("One", third, added: true);
        ImmutableDictionary<string, SubscriptionBucket<object>> before = groups.Snapshot();

        groups.Update("ONE", second, added: false);
        groups.Update("one", first, added: false);
        ImmutableDictionary<string, SubscriptionBucket<object>> single = groups.Snapshot();
        string? removedKey = groups.Update("One", third, added: false);
        string? addedKey = groups.Update("ONE", second, added: true);

        List<object> earlierMembers = [];
        foreach (object member in before["one"]) earlierMembers.Add(member);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(removedKey, Is.EqualTo("one"));
            Assert.That(addedKey, Is.EqualTo("ONE"));
            Assert.That(earlierMembers, Is.EquivalentTo(new[] { first, second, third }));
            Assert.That(single["one"].IsSingle, Is.True);
            Assert.That(single["one"].First, Is.SameAs(third));
            Assert.That(groups.Snapshot()["ONE"].First, Is.SameAs(second));
        }
    }

    [Test]
    public void Subscriber_joining_after_dispatch_receives_the_next_matching_block([Values] bool logs)
    {
        using Fixture fixture = new();
        ReceiptsEventArgs first = CreateEvent(removed: false, logIndexPerReceipt: false);
        (CollectingClient original, _) = logs ? fixture.SubscribeToLogs(TestItem.AddressB, 1) : fixture.SubscribeToReceipts([TestItem.KeccakC], 1);
        fixture.Monitor.Raise(first);
        Assert.That(original.Received.Wait(DeliveryTimeout), Is.True);

        ReceiptsEventArgs next = CreateEvent(removed: false, logIndexPerReceipt: false, blockNumber: first.BlockHeader.Number + 1);
        (CollectingClient joining, Subscription sub) = logs ? fixture.SubscribeToLogs(TestItem.AddressC, 1) : fixture.SubscribeToReceipts([TestItem.KeccakD], 1);
        fixture.Monitor.Raise(next);

#pragma warning disable NUnit2045 // Wait before reading the client's messages.
        Assert.That(joining.Received.Wait(DeliveryTimeout), Is.True);
#pragma warning restore NUnit2045
        Assert.That(joining.Messages, Is.EqualTo(logs
            ? ExpectedLogMessages(next, sub.Id, TestItem.AddressC)
            : ExpectedReceiptMessages(next, sub.Id, [TestItem.KeccakD])));
    }

    [Test]
    public void Subscribing_and_unsubscribing_while_events_are_delivered_keeps_every_message_intact()
    {
        const int events = 50;
        ReceiptsEventArgs[] published = [.. Enumerable.Range(0, events).Select(static i => CreateEvent(removed: i % 2 == 1, logIndexPerReceipt: false))];
        using Fixture fixture = new();
        int expectedPerEvent = ExpectedLogs(published[0], TestItem.AddressA).Count;
        (CollectingClient Client, Subscription Subscription)[] subscribers =
        [
            fixture.SubscribeToLogs(TestItem.AddressA, events * expectedPerEvent),
            fixture.SubscribeToLogs(TestItem.AddressA, events * expectedPerEvent),
        ];

        using CancellationTokenSource stop = new();
        Task churn = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                (_, Subscription same) = fixture.SubscribeToLogs(TestItem.AddressA, int.MaxValue);
                (_, Subscription unfiltered) = fixture.SubscribeToLogs((Address?)null, int.MaxValue);
                same.Dispose();
                unfiltered.Dispose();
            }
        });

        foreach (ReceiptsEventArgs e in published) fixture.Monitor.Raise(e);
        foreach ((CollectingClient client, _) in subscribers) Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
        stop.Cancel();
        churn.Wait();

        foreach ((CollectingClient client, Subscription subscription) in subscribers)
        {
            Assert.That(client.Messages, Is.EqualTo(published.SelectMany(e => ExpectedLogMessages(e, subscription.Id, TestItem.AddressA))));
        }
    }

    [Test]
    public void Log_index_checks_topic_arity_and_other_constraints_after_selecting_candidates([Values(0, 1, 65)] int addressCount)
    {
        using Fixture fixture = new();
        fixture.SubscribeToLogs(TestItem.AddressC, 0);
        Address[] addresses = [.. Enumerable.Range(0, addressCount).Select(i => i == 0 ? TestItem.AddressA : Address.FromNumber((uint)i))];
        Hash256[] alternatives = addressCount == 65
            ? [TestItem.KeccakA, .. Enumerable.Range(0, 65).Select(i => Keccak.Compute(BitConverter.GetBytes(i)))]
            : [TestItem.KeccakA, TestItem.KeccakA];
        Hash256[]?[] topics = [alternatives, []];
        Hash256[] original = [.. alternatives];
        (CollectingClient client, Subscription subscription) = fixture.SubscribeToLogs(addresses, 2, topics);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(alternatives, Is.EqualTo(original));
            Assert.That(topics[1], Is.Empty);
        }
        Array.Fill(alternatives, TestItem.KeccakC);
        topics[1] = [TestItem.KeccakC];
        BlockHeader header = Build.A.BlockHeader.TestObject;
        LogEntry shortLog = new(TestItem.AddressA, [], [TestItem.KeccakA]);
        LogEntry wrongTopic = new(TestItem.AddressA, [], [TestItem.KeccakB, TestItem.KeccakA]);
        LogEntry match = new(TestItem.AddressA, [], [TestItem.KeccakA, TestItem.KeccakB]);
        TxReceipt receipt = Build.A.Receipt.WithLogs(shortLog, wrongTopic, match).TestObject;
        header.Bloom = receipt.Bloom;
        ReceiptsEventArgs removed = new(header, [receipt], true);
        ReceiptsEventArgs added = new(header, [receipt]);
        fixture.Monitor.Raise(removed);
        fixture.Monitor.Raise(added);

#pragma warning disable NUnit2045 // Wait before reading the client's messages.
        Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
#pragma warning restore NUnit2045
        Assert.That(client.Messages, Is.EqualTo(new[] { removed, added }.Select(e =>
            Message(new FilterLog(2, receipt, match, header.Timestamp, e.WasRemoved), subscription.Id))));
    }

    [Test]
    public void Rejoining_a_later_topic_slot_delivers_only_matching_logs(
        [Range(1, 4)] int slot, [Values] bool withAddress, [Values] bool logIndexPerReceipt)
    {
        using Fixture fixture = new();
        fixture.SubscribeToLogs(null, 0, [[TestItem.KeccakD]]);
        Hash256[]?[] filter = new Hash256[]?[slot + 1];
        filter[0] = [TestItem.KeccakA];
        filter[slot] = [TestItem.KeccakB];
        (_, Subscription leaving) = fixture.SubscribeToLogs(null, 0, filter);
        leaving.Dispose();
        (CollectingClient client, Subscription sub) = fixture.SubscribeToLogs(withAddress ? [TestItem.AddressA] : null, withAddress ? 1 : 2, filter);

        Hash256[] topics = [TestItem.KeccakA, .. Enumerable.Repeat(TestItem.KeccakC, Math.Max(3, slot))];
        topics[slot] = TestItem.KeccakB;
        Hash256[] misplaced = [.. topics];
        int otherSlot = slot % 3 + 1;
        (misplaced[slot], misplaced[otherSlot]) = (misplaced[otherSlot], misplaced[slot]);
        LogEntry wrongSlot = new(TestItem.AddressA, [], misplaced);
        LogEntry tooShort = new(TestItem.AddressA, [], topics[..slot]);
        LogEntry otherAddress = new(TestItem.AddressB, [], topics);
        LogEntry match = new(TestItem.AddressA, [], topics);
        TxReceipt prefix = Build.A.Receipt.WithIndex(0).WithLogs(wrongSlot, tooShort).TestObject;
        TxReceipt receipt = Build.A.Receipt.WithIndex(1).WithLogs(otherAddress, match).TestObject;
        BlockHeader header = Build.A.BlockHeader.WithBloom(new Bloom(new[] { wrongSlot, tooShort, otherAddress, match })).TestObject;
        fixture.Monitor.Raise(new ReceiptsEventArgs(header, [prefix, receipt], logIndexPerReceipt: logIndexPerReceipt));

        int first = logIndexPerReceipt ? 0 : 2;
        List<string> expected = [];
        if (!withAddress) expected.Add(Message(new FilterLog(first, receipt, otherAddress, header.Timestamp, false), sub.Id));
        expected.Add(Message(new FilterLog(first + 1, receipt, match, header.Timestamp, false), sub.Id));
#pragma warning disable NUnit2045 // Wait before reading the client's messages.
        Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
#pragma warning restore NUnit2045
        Assert.That(client.Messages, Is.EqualTo(expected));
    }

    [Test]
    public void Log_subscriptions_skip_receipts_without_logs([Values(0, 1, 65)] int addressCount)
    {
        using Fixture fixture = new();
        ReceiptsEventArgs original = CreateEvent(removed: false, logIndexPerReceipt: false);
        Address[]? addresses = addressCount == 0 ? null
            : [TestItem.AddressA, .. Enumerable.Range(1, addressCount - 1).Select(i => Address.FromNumber((uint)i))];
        Address? expectedAddress = addresses is null ? null : TestItem.AddressA;
        int count = ExpectedLogs(original, expectedAddress).Count;
        (CollectingClient client, Subscription subscription) = fixture.SubscribeToLogs(addresses, count);
        if (addresses is not null) fixture.SubscribeToLogs(addresses, count);

        fixture.Monitor.Raise(new ReceiptsEventArgs(original.BlockHeader, [original.TxReceipts[0], new TxReceipt(), original.TxReceipts[1]]));

#pragma warning disable NUnit2045 // Wait before reading the client's messages.
        Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
#pragma warning restore NUnit2045
        Assert.That(client.Messages, Is.EqualTo(ExpectedLogMessages(original, subscription.Id, expectedAddress)));
    }

    [Test]
    public void Subscribers_sharing_a_log_predicate_keep_their_own_block_bounds()
    {
        using Fixture fixture = new();
        ReceiptsEventArgs inRange = CreateEvent(removed: false, logIndexPerReceipt: false);
        ReceiptsEventArgs later = CreateScanEvent(removed: false, logIndexPerReceipt: false);
        int firstCount = ExpectedLogs(inRange, TestItem.AddressA).Count;
        (CollectingClient bounded, Subscription limited) = fixture.SubscribeToLogs([TestItem.AddressA], firstCount, toBlock: new BlockParameter(inRange.BlockHeader.Number));
        (CollectingClient open, Subscription all) = fixture.SubscribeToLogs(TestItem.AddressA, firstCount + ExpectedLogs(later, TestItem.AddressA).Count);
        fixture.Monitor.Raise(later);
        fixture.Monitor.Raise(inRange);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounded.Received.Wait(DeliveryTimeout), Is.True);
            Assert.That(open.Received.Wait(DeliveryTimeout), Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bounded.Messages, Is.EqualTo(ExpectedLogMessages(inRange, limited.Id, TestItem.AddressA)));
            Assert.That(open.Messages, Is.EqualTo(new[] { later, inRange }.SelectMany(e => ExpectedLogMessages(e, all.Id, TestItem.AddressA))));
        }
    }

    [Test]
    public void Dense_log_filter_streams_from_its_first_match_when_the_block_exceeds_the_location_budget([Values(1, 65)] int addressCount)
    {
        const int matches = 5_000;
        using Fixture fixture = new();
        fixture.SubscribeToLogs(TestItem.AddressC, 0);
        Address[] addresses = [TestItem.AddressA, .. Enumerable.Range(1, addressCount - 1).Select(i => Address.FromNumber((uint)i))];
        (CollectingClient client, Subscription sub) = fixture.SubscribeToLogs(addresses, matches);
        LogEntry miss = new(TestItem.AddressB, [], []);
        LogEntry hit = new(TestItem.AddressA, [], []);
        TxReceipt prefix = Build.A.Receipt.WithLogs(miss, miss).TestObject;
        TxReceipt dense = Build.A.Receipt.WithLogs([miss, .. Enumerable.Repeat(hit, matches)]).TestObject;
        BlockHeader header = Build.A.BlockHeader.WithBloom(new Bloom(new[] { miss, hit })).TestObject;
        ReceiptsEventArgs e = new(header, [prefix, dense]);
        fixture.Monitor.Raise(e);

#pragma warning disable NUnit2045 // Wait before reading the client's messages.
        Assert.That(client.Received.Wait(DeliveryTimeout), Is.True);
#pragma warning restore NUnit2045
        Assert.That(client.Messages, Is.EqualTo(ExpectedLogMessages(e, sub.Id, TestItem.AddressA)));
    }

    private static bool IsStoredForLateReader<TKey>(ReceiptsEventPayloadCache<TKey> cache, ReceiptsEventArgs e) where TKey : class
    {
        using ReceiptsEventPayloadCache<TKey>.Membership probe = cache.Join(null);
        return probe.ForEvent(e).TryGet(0, out _);
    }

    private static LogsFilter LogsKey(BlockParameter toBlock, Address[]? addresses, Hash256[]?[] topics) => new()
    {
        ToBlock = toBlock,
        Address = addresses is null ? null : [.. addresses.Select(static a => new AddressAsKey(a))],
        Topics = topics
    };

    /// <summary>Two receipts of <see cref="LogsPerReceipt"/> logs: positions 0 and 2 come from address A, 1 from B and 3 from C.</summary>
    private static ReceiptsEventArgs CreateEvent(bool removed, bool logIndexPerReceipt, ulong blockNumber = 7)
    {
        BlockHeader header = Build.A.BlockHeader.WithNumber(blockNumber).TestObject;
        LogEntry fromA = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
        LogEntry fromB = Build.A.LogEntry.WithAddress(TestItem.AddressB).WithTopics(TestItem.KeccakB).TestObject;
        LogEntry fromC = Build.A.LogEntry.WithAddress(TestItem.AddressC).WithData(TestItem.RandomDataC).TestObject;
        TxReceipt[] receipts =
        [
            Build.A.Receipt.WithBlockNumber(header.Number).WithBlockHash(header.Hash).WithIndex(0).WithTransactionHash(TestItem.KeccakC).WithLogs(fromA, fromB).TestObject,
            Build.A.Receipt.WithBlockNumber(header.Number).WithBlockHash(header.Hash).WithIndex(1).WithTransactionHash(TestItem.KeccakD).WithLogs(fromA, fromC).TestObject,
        ];
        header.Bloom = new Bloom(new[] { fromA, fromB, fromC });
        return new ReceiptsEventArgs(header, receipts, removed, logIndexPerReceipt);
    }

    private static List<FilterLog> ExpectedLogs(ReceiptsEventArgs e, Address? address)
    {
        List<FilterLog> logs = [];
        int position = 0;
        foreach (TxReceipt receipt in e.TxReceipts)
        {
            for (int inReceipt = 0; inReceipt < receipt.Logs!.Length; inReceipt++, position++)
            {
                if (address is not null && receipt.Logs[inReceipt].Address != address) continue;

                logs.Add(new FilterLog(e.LogIndexPerReceipt ? inReceipt : position, receipt, receipt.Logs[inReceipt], e.BlockHeader.Timestamp, e.WasRemoved));
            }
        }

        return logs;
    }

    /// <summary>
    /// Receipts of 2, 1, 4, 0 and 2 logs: address C's logs are at positions 4, 6 and 8 (the second log of the third
    /// receipt first), and the second receipt's bloom matches C although its only log is from A.
    /// </summary>
    private static ReceiptsEventArgs CreateScanEvent(bool removed, bool logIndexPerReceipt)
    {
        BlockHeader header = Build.A.BlockHeader.WithNumber(8).TestObject;
        LogEntry fromA = Build.A.LogEntry.WithAddress(TestItem.AddressA).WithTopics(TestItem.KeccakA).WithData(TestItem.RandomDataA).TestObject;
        LogEntry fromB = Build.A.LogEntry.WithAddress(TestItem.AddressB).WithTopics(TestItem.KeccakB).TestObject;
        LogEntry fromC = Build.A.LogEntry.WithAddress(TestItem.AddressC).WithData(TestItem.RandomDataC).TestObject;
        LogEntry otherC = Build.A.LogEntry.WithAddress(TestItem.AddressC).WithTopics(TestItem.KeccakC).TestObject;
        TxReceipt[] receipts =
        [
            Receipt(header, 0, fromB, fromA),
            Build.A.Receipt.WithBlockNumber(header.Number).WithBlockHash(header.Hash).WithIndex(1).WithLogs(fromA).WithBloom(new Bloom(new[] { fromA, fromC })).TestObject,
            Receipt(header, 2, fromA, fromC, fromB, otherC),
            Receipt(header, 3),
            Receipt(header, 4, fromB, fromC),
        ];
        header.Bloom = new Bloom(new[] { fromA, fromB, fromC, otherC });
        return new ReceiptsEventArgs(header, receipts, removed, logIndexPerReceipt);

        static TxReceipt Receipt(BlockHeader header, int index, params LogEntry[] logs) =>
            Build.A.Receipt.WithBlockNumber(header.Number).WithBlockHash(header.Hash).WithIndex(index).WithLogs(logs).TestObject;
    }

    private static List<ReceiptForRpc> ExpectedReceipts(ReceiptsEventArgs e, Hash256[]? hashes) =>
        [.. e.TxReceipts
            .Select((receipt, i) => (receipt, i))
            .Where(r => hashes is null || hashes.Contains(r.receipt.TxHash!))
            .Select(r => new ReceiptForRpc(r.receipt.TxHash!, r.receipt, e.BlockHeader.Timestamp, new TxGasInfo(), e.LogIndexPerReceipt ? 0 : r.i * LogsPerReceipt))];

    private static IEnumerable<string> ExpectedLogMessages(ReceiptsEventArgs e, string subscriptionId, Address? address) =>
        ExpectedLogs(e, address).Select(log => Message(log, subscriptionId));

    private static IEnumerable<string> ExpectedReceiptMessages(ReceiptsEventArgs e, string subscriptionId, Hash256[]? hashes)
    {
        ReceiptForRpc[] receipts = [.. ExpectedReceipts(e, hashes)];
        return receipts.Length == 0 ? [] : [Message(receipts, subscriptionId)];
    }

    private static string Message<T>(T result, string subscriptionId) => RpcTest.SerializeResponse(new JsonRpcSubscriptionResponse<T>
    {
        Params = new JsonRpcSubscriptionResult<T> { Result = result, Subscription = subscriptionId },
        MethodName = SubscriptionMethodName.EthSubscription
    });

    /// <summary>A factory's logs and receipts subscriptions, created as the factory does but with their caches at hand.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly FilterStore _filterStore = new(new TimerFactory());
        private readonly IBlockTree _blockTree = Substitute.For<IBlockTree>();
        private readonly List<Subscription> _subscriptions = [];

        private readonly LogsSubscription.Hub _logs;
        private readonly TransactionReceiptsSubscription.Hub _receipts;
        public ReceiptMonitor Monitor { get; } = new();

        public Fixture()
        {
            _logs = new(Monitor, NullBlockTimestampMsProvider.Instance);
            _receipts = new(Monitor, MainnetSpecProvider.Instance, NullBlockTimestampMsProvider.Instance);
        }

        public ReceiptsEventPayloadCache<LogsFilter> LogPayloads { get; } = LogsSubscription.CreatePayloadCache();
        public ReceiptsEventPayloadCache<HashSet<ValueHash256>> ReceiptPayloads { get; } = TransactionReceiptsSubscription.CreatePayloadCache();

        public (CollectingClient, Subscription) SubscribeToLogs(Address? address, int expectedMessages) =>
            SubscribeToLogs(address is null ? null : [address], expectedMessages);

        public (CollectingClient, Subscription) SubscribeToLogs(Address[]? addresses, int expectedMessages, Hash256[]?[]? topics = null, BlockParameter? toBlock = null)
        {
            CollectingClient client = new(expectedMessages);
            LogsFilter? filter = addresses is null && topics is null && toBlock is null ? null : new()
            {
                ToBlock = toBlock ?? BlockParameter.Latest,
                Address = addresses is null ? null : [.. addresses.Select(static a => new AddressAsKey(a))],
                Topics = topics
            };
            return Track(client, new LogsSubscription(client, Monitor, _filterStore, _blockTree, NullLogManager.Instance, LogPayloads, filter, _logs));
        }

        public (CollectingClient, Subscription) SubscribeToReceipts(Hash256[]? hashes, int expectedMessages)
        {
            CollectingClient client = new(expectedMessages);
            TransactionHashesFilter? filter = hashes is null ? null : new() { TransactionHashes = [.. hashes.Select(static h => h.ValueHash256)] };
            return Track(client, new TransactionReceiptsSubscription(client, Monitor, _blockTree, MainnetSpecProvider.Instance, NullLogManager.Instance, ReceiptPayloads, filter, _receipts));
        }

        private (CollectingClient, Subscription) Track(CollectingClient client, Subscription subscription)
        {
            lock (_subscriptions) _subscriptions.Add(subscription);
            return (client, subscription);
        }

        public void Dispose()
        {
            lock (_subscriptions)
            {
                foreach (Subscription subscription in _subscriptions) subscription.Dispose();
            }

            _filterStore.Dispose();
        }
    }

    private sealed class ReceiptMonitor : IReceiptMonitor
    {
        public event EventHandler<ReceiptsEventArgs>? ReceiptsInserted;

        public void Raise(ReceiptsEventArgs e) => ReceiptsInserted?.Invoke(this, e);

        public void Dispose() { }
    }

    /// <summary>Serializes each message as it is sent, since the subscription disposes it afterwards.</summary>
    private sealed class CollectingClient(int expectedMessages) : IJsonRpcDuplexClient
    {
        public int ExpectedMessages => expectedMessages;
        public List<string> Messages { get; } = [];
        public ManualResetEventSlim Received { get; } = new();

        public string Id => "test";

        public event EventHandler? Closed { add { } remove { } }

        public Task<int> SendJsonRpcResult(JsonRpcResult result, CancellationToken cancellationToken = default)
        {
            Messages.Add(RpcTest.SerializeResponse(result.Response));
            if (Messages.Count == expectedMessages) Received.Set();
            return Task.FromResult(0);
        }

        public void Dispose() => Received.Dispose();
    }
}
