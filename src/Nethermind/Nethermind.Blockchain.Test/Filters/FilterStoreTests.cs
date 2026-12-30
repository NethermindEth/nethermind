// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Facade.Filters;
using Nethermind.Int256;
using Nethermind.Facade.Filters.Topics;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using NUnit.Framework;
using NSubstitute;

namespace Nethermind.Blockchain.Test.Filters;

[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class FilterStoreTests
{
    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_save_and_load_block_filter()
    {
        FilterStore store = new(new TimerFactory());
        BlockFilter filter = store.CreateBlockFilter();
        store.TrySaveFilter(filter);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.FilterExists(filter.Id), Is.True, "exists");
            Assert.That(store.GetFilterType(filter.Id), Is.EqualTo(FilterType.BlockFilter), "type");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_save_and_load_log_filter()
    {
        FilterStore store = new(new TimerFactory());
        LogFilter filter = store.CreateLogFilter(new BlockParameter(1), new BlockParameter(2));
        store.TrySaveFilter(filter);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.FilterExists(filter.Id), Is.True, "exists");
            Assert.That(store.GetFilterType(filter.Id), Is.EqualTo(FilterType.LogFilter), "type");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Cannot_overwrite_filters()
    {
        FilterStore store = new(new TimerFactory());

        BlockFilter externalFilter = new(100);
        store.TrySaveFilter(externalFilter);
        Assert.That(store.TrySaveFilter(externalFilter), Is.False);
    }

    [Test]
    public void Installed_filters_share_the_limit_and_removal_releases_a_slot()
    {
        using FilterStore store = new(new TimerFactory(), FilterStore.DefaultTimeout, FilterStore.DefaultCleanupInterval, maxFiltersPerOwner: 0, maxFilters: 1);
        BlockFilter first = store.CreateBlockFilter();
        PendingTransactionFilter next = store.CreatePendingTransactionFilter();
        bool saved = store.TrySaveFilter(first);

        Assert.Throws<FilterLimitExceededException>(() => store.TrySaveFilter(next));
        bool removed = store.RemoveFilter(first.Id);
        bool savedAfterRemoval = store.TrySaveFilter(next);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved, Is.True);
            Assert.That(removed, Is.True);
            Assert.That(savedAfterRemoval, Is.True);
            Assert.That(store.FilterExists(next.Id), Is.True);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Externally_created_filter_is_stored_with_its_own_id()
    {
        FilterStore store = new(new TimerFactory());

        BlockFilter externalFilter = new(100);
        store.TrySaveFilter(externalFilter);
        LogFilter filter = store.CreateLogFilter(new BlockParameter(1), new BlockParameter(2));
        store.TrySaveFilter(filter);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.FilterExists(100), Is.True, "exists 100");
            Assert.That(store.FilterExists(filter.Id), Is.True, "exists created");
            Assert.That(store.GetFilterType(filter.Id), Is.EqualTo(FilterType.LogFilter), "type");
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Ids_do_not_follow_from_the_ids_of_other_filters()
    {
        using FilterStore store = new(new TimerFactory());
        List<UInt256> ids = [];
        for (int i = 0; i < 32; i++)
        {
            FilterBase filter = (i % 3) switch
            {
                0 => store.CreateBlockFilter(),
                1 => store.CreatePendingTransactionFilter(),
                _ => store.CreateLogFilter(BlockParameter.Earliest, BlockParameter.Latest)
            };
            Assert.That(store.TrySaveFilter(filter), Is.True);
            ids.Add(filter.Id);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ids, Is.Unique);
            Assert.That(ids, Has.Some.GreaterThan((UInt256)ulong.MaxValue), "ids use more than 64 bits");
            foreach (UInt256 id in ids)
            {
                Assert.That(store.FilterExists(id + 1) || store.FilterExists(id - 1), Is.False, "no filter has a neighbouring id");
            }
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Remove_filter_removes_and_notifies()
    {
        FilterStore store = new(new TimerFactory());
        BlockFilter filter = store.CreateBlockFilter();
        store.TrySaveFilter(filter);
        int notifications = 0;
        store.FilterRemoved += (s, e) => notifications++;

#pragma warning disable NUnit2045 // Filter removal must succeed before checking its notifications and stored state.
        Assert.That(store.RemoveFilter(filter.Id), Is.True, "removed");
#pragma warning restore NUnit2045
        using (Assert.EnterMultipleScope())
        {
            Assert.That(notifications, Is.EqualTo(1), "notified");
            Assert.That(store.FilterExists(filter.Id), Is.False, "exists");
        }

#pragma warning disable NUnit2045 // Check the repeated removal before inspecting its notification count.
        Assert.That(store.RemoveFilter(filter.Id), Is.False, "removed again");
#pragma warning restore NUnit2045
        Assert.That(notifications, Is.EqualTo(1), "notified again");
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void Can_get_filters_by_type()
    {
        FilterStore store = new(new TimerFactory());
        BlockFilter filter1 = store.CreateBlockFilter();
        store.TrySaveFilter(filter1);
        LogFilter filter2 = store.CreateLogFilter(new BlockParameter(1), new BlockParameter(2));
        store.TrySaveFilter(filter2);

        LogFilter[] logFilters = store.GetFilters<LogFilter>().ToArray();
        BlockFilter[] blockFilters = store.GetFilters<BlockFilter>().ToArray();

        Assert.That(logFilters.Length, Is.EqualTo(1), "log filters length");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logFilters[0].Id, Is.EqualTo(filter2.Id), "log filters ids");
            Assert.That(blockFilters.Length, Is.EqualTo(1), "block Filters length");
        }
        Assert.That(blockFilters[0].Id, Is.EqualTo(filter1.Id), "block filters ids");
    }

    public static IEnumerable CorrectlyCreatesAddressFilterTestCases
    {
        get
        {
            yield return new TestCaseData(null, AddressFilter.AnyAddress)
                .SetName("Correctly_creates_address_filter_any_address");
            yield return new TestCaseData(new HashSet<AddressAsKey> { new(TestItem.AddressA) }, new AddressFilter(TestItem.AddressA))
                .SetName("Correctly_creates_address_filter_single_address");
            yield return new TestCaseData(new HashSet<AddressAsKey> { new(TestItem.AddressA), new(TestItem.AddressB) },
                new AddressFilter([TestItem.AddressA, TestItem.AddressB]))
                .SetName("Correctly_creates_address_filter_multiple_addresses");
        }
    }

    [TestCaseSource(nameof(CorrectlyCreatesAddressFilterTestCases))]
    public void Correctly_creates_address_filter(HashSet<AddressAsKey> address, AddressFilter expected)
    {
        BlockParameter from = new(100);
        BlockParameter to = new(BlockParameterType.Latest);
        FilterStore store = new(new TimerFactory());
        LogFilter filter = store.CreateLogFilter(from, to, address);
        Assert.That(filter.AddressFilter.Addresses, Is.EquivalentTo(expected.Addresses));
    }

    public static IEnumerable CorrectlyCreatesTopicsFilterTestCases
    {
        get
        {
            yield return new TestCaseData(null, SequenceTopicsFilter.AnyTopic)
                .SetName("Correctly_creates_topics_filter_any_topic");

            yield return new TestCaseData(new[] { new[] { TestItem.KeccakA } },
                new SequenceTopicsFilter(new SpecificTopic(TestItem.KeccakA)))
                .SetName("Correctly_creates_topics_filter_single_topic");

            yield return new TestCaseData(new[] { new[] { TestItem.KeccakA }, new[] { TestItem.KeccakB } },
                new SequenceTopicsFilter(new SpecificTopic(TestItem.KeccakA), new SpecificTopic(TestItem.KeccakB)))
                .SetName("Correctly_creates_topics_filter_topic_sequence");

            yield return new TestCaseData(new[] { null, new[] { TestItem.KeccakB } },
                new SequenceTopicsFilter(AnyTopic.Instance, new SpecificTopic(TestItem.KeccakB)))
                .SetName("Correctly_creates_topics_filter_any_then_specific");

            yield return new TestCaseData(
                new[] { new[] { TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC }, new[] { TestItem.KeccakD } },
                new SequenceTopicsFilter(
                    new OrExpression(new SpecificTopic(TestItem.KeccakA), new SpecificTopic(TestItem.KeccakB),
                        new SpecificTopic(TestItem.KeccakC)), new SpecificTopic(TestItem.KeccakD)))
                .SetName("Correctly_creates_topics_filter_or_then_specific");
        }
    }

    [TestCaseSource(nameof(CorrectlyCreatesTopicsFilterTestCases))]
    public void Correctly_creates_topics_filter(Hash256[]?[]? topics, TopicsFilter expected)
    {
        BlockParameter from = new(100);
        BlockParameter to = new(BlockParameterType.Latest);
        FilterStore store = new(new TimerFactory());
        LogFilter filter = store.CreateLogFilter(from, to, null, topics);
        Assert.That(filter.TopicsFilter, Is.EqualTo(expected).Using<TopicsFilter>(TopicsFiltersEqual));
    }

    private static bool TopicsFiltersEqual(TopicsFilter? actual, TopicsFilter? expected)
    {
        if (actual is null || expected is null)
        {
            return actual is null && expected is null;
        }

        return actual.GetType() == expected.GetType()
            && actual.AcceptsAnyBlock == expected.AcceptsAnyBlock
            && actual.Expressions.SequenceEqual(expected.Expressions);
    }

    [Test]
    public void CleanUps_filters()
    {
        List<UInt256> removedFilterIds = [];
        ITimer timer = Substitute.For<ITimer>();
        ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
        timerFactory.CreateTimer(Arg.Any<TimeSpan>()).Returns(timer);
        using FilterStore store = new(timerFactory, (int)TimeSpan.FromDays(1).TotalMilliseconds);
        store.FilterRemoved += (_, e) => removedFilterIds.Add(e.FilterId);
        UInt256[] ids =
        [
            SaveAndGetId(store.CreateBlockFilter()),
            SaveAndGetId(store.CreateBlockFilter()),
            SaveAndGetId(store.CreateLogFilter(BlockParameter.Earliest, BlockParameter.Latest)),
            SaveAndGetId(store.CreatePendingTransactionFilter())
        ];
        DateTimeOffset stale = DateTimeOffset.UtcNow.AddDays(-2);
        foreach (FilterBase filter in store.GetFilters<FilterBase>()) filter.LastUsed = stale;
        store.RefreshFilter(ids[0]);
        timer.ClearReceivedCalls();
        timer.Elapsed += Raise.Event();
        timer.Received(1).Enabled = true;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.FilterExists(ids[0]), Is.True, "refreshed filter survives cleanup");
            Assert.That(store.FilterExists(ids[1]), Is.False, "stale block filter is removed");
            Assert.That(store.FilterExists(ids[2]), Is.False, "stale log filter is removed");
            Assert.That(store.FilterExists(ids[3]), Is.False, "stale pending-transaction filter is removed");
            Assert.That(removedFilterIds, Is.EquivalentTo(ids[1..]));
        }

        store.GetFilter<BlockFilter>(ids[0])!.LastUsed = stale;
        timer.ClearReceivedCalls();
        timer.Elapsed += Raise.Event();
        timer.Received(1).Enabled = true;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.FilterExists(ids[0]), Is.False, "the refreshed filter is removed once stale");
            Assert.That(removedFilterIds, Is.EquivalentTo(ids));
        }

        UInt256 SaveAndGetId(FilterBase filter)
        {
            store.TrySaveFilter(filter);
            return filter.Id;
        }
    }

    [Test]
    public void Cleanup_failure_restarts_timer()
    {
        ITimer timer = Substitute.For<ITimer>();
        ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
        timerFactory.CreateTimer(Arg.Any<TimeSpan>()).Returns(timer);
        using FilterStore store = new(timerFactory);
        store.FilterRemoved += (_, _) => throw new InvalidOperationException();
        BlockFilter filter = store.CreateBlockFilter();
        store.TrySaveFilter(filter);
        filter.LastUsed = DateTimeOffset.UtcNow.AddDays(-1);
        timer.ClearReceivedCalls();

        Assert.Throws<InvalidOperationException>(() => timer.Elapsed += Raise.Event());

        timer.Received(1).Enabled = true;
    }

    private static readonly UInt128 FirstOwner = 1;
    private static readonly UInt128 SecondOwner = 2;

    [Test]
    public void Positional_fourth_argument_limits_each_owner()
    {
        using FilterStore store = new(new TimerFactory(), FilterStore.DefaultTimeout, FilterStore.DefaultCleanupInterval, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner), Is.True);
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), SecondOwner), Is.True, "each owner has a filter of its own");
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner), Is.False, "the owner is at its limit");
        }
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void Filters_are_not_limited_when_the_shared_limit_is_not_positive(int maxFilters)
    {
        using FilterStore store = new(new TimerFactory(), FilterStore.DefaultTimeout, FilterStore.DefaultCleanupInterval, maxFiltersPerOwner: 0, maxFilters);

        for (int i = 0; i < 3; i++)
        {
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter()), Is.True);
        }
    }

    [Test]
    public void Owner_cannot_save_more_filters_than_the_limit_while_others_can()
    {
        using FilterStore store = new(new TimerFactory(), maxFiltersPerOwner: 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner), Is.True);
            Assert.That(store.TrySaveFilter(store.CreatePendingTransactionFilter(), FirstOwner), Is.True);
            BlockFilter rejected = store.CreateBlockFilter();
            Assert.That(store.TrySaveFilter(rejected, FirstOwner), Is.False);
            Assert.That(store.FilterExists(rejected.Id), Is.False, "the rejected filter is not stored");
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), SecondOwner), Is.True);
        }
    }

    [Test]
    public void Removing_a_filter_frees_a_slot_for_its_owner([Values] bool removeStale)
    {
        ITimer timer = Substitute.For<ITimer>();
        ITimerFactory timerFactory = Substitute.For<ITimerFactory>();
        timerFactory.CreateTimer(Arg.Any<TimeSpan>()).Returns(timer);
        using FilterStore store = new(timerFactory, maxFiltersPerOwner: 1);
        BlockFilter filter = store.CreateBlockFilter();
        store.TrySaveFilter(filter, FirstOwner);
        Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner), Is.False);

        if (removeStale)
        {
            filter.LastUsed = DateTimeOffset.UtcNow.AddDays(-1);
            timer.Elapsed += Raise.Event();
        }
        else
        {
            store.RemoveFilter(filter.Id);
        }

        Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner), Is.True);
    }

    [Test]
    public void Removing_a_filter_twice_frees_only_one_slot()
    {
        using FilterStore store = new(new TimerFactory(), maxFiltersPerOwner: 2);
        BlockFilter first = store.CreateBlockFilter();
        store.TrySaveFilter(first, FirstOwner);
        store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner);

        store.RemoveFilter(first.Id);
        store.RemoveFilter(first.Id);
        store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner);

        Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner), Is.False);
    }

    [Test]
    public void Rejected_duplicate_keeps_the_stored_owner_and_takes_no_slot()
    {
        using FilterStore store = new(new TimerFactory(), maxFiltersPerOwner: 1);
        BlockFilter filter = store.CreateBlockFilter();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.TrySaveFilter(filter, FirstOwner), Is.True);
            Assert.That(store.TrySaveFilter(filter, SecondOwner), Is.False);
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), SecondOwner), Is.True, "the duplicate took no slot of the second owner");
            store.RemoveFilter(filter.Id);
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), FirstOwner), Is.True, "removal released the first owner's slot");
        }
    }

    [TestCase(0, true)]
    [TestCase(0, false)]
    [TestCase(1, false)]
    public void Filters_are_not_limited_when_limit_is_disabled_or_owner_is_unknown(int maxFiltersPerOwner, bool hasOwner)
    {
        UInt128? owner = hasOwner ? FirstOwner : null;
        using FilterStore store = new(new TimerFactory(), maxFiltersPerOwner: maxFiltersPerOwner);

        for (int i = 0; i < 5; i++)
        {
            Assert.That(store.TrySaveFilter(store.CreateBlockFilter(), owner), Is.True);
        }
    }
}
