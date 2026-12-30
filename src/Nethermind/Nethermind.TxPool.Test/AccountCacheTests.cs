// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Test;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

[TestFixture, Parallelizable(ParallelScope.All)]
public class AccountCacheTests
{
    public enum Eviction { Reset, Removal }

    public enum Removal { OtherShard, NoAddress, SameShard }

    private static readonly AccountStruct BeforeEviction = new(1, 100);
    private static readonly AccountStruct AfterEviction = new(2, 200);

    [Test]
    public void RemoveAccounts_drops_only_the_given_accounts_in_every_shard()
    {
        CountingAccounts provider = new();
        TxPool.AccountCache cache = new(provider);

        // The low nibble of the last address byte picks the shard, so 64 addresses fill each of the 16 shards four times.
        // The first half is removed, which leaves two removed and two kept addresses in every shard.
        Address[] addresses = new Address[64];
        for (byte i = 0; i < addresses.Length; i++)
        {
            byte[] bytes = new byte[Address.Size];
            bytes[0] = 1;
            bytes[^1] = i;
            addresses[i] = new Address(bytes);
            cache.TryGetAccount(addresses[i], out _);
        }

        using ArrayPoolList<AddressAsKey> changed = new(addresses.Length / 2);
        long version = cache.Version;
        cache.RemoveAccounts(changed);
        Assert.That(cache.Version, Is.EqualTo(version));
        for (int i = 0; i < addresses.Length / 2; i++) changed.Add(addresses[i]);
        cache.RemoveAccounts(changed);

        Assert.That(cache.Version, Is.GreaterThan(version));
        foreach (Address address in addresses) cache.TryGetAccount(address, out _);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < addresses.Length; i++)
            {
                Assert.That(provider.Reads[addresses[i]], Is.EqualTo(i < addresses.Length / 2 ? 2 : 1), $"address {i}");
            }
        }
    }

    [Test]
    public void Reset_drops_the_accounts_in_every_shard()
    {
        CountingAccounts provider = new();
        TxPool.AccountCache cache = new(provider);

        Address[] addresses = new Address[64];
        for (int i = 0; i < addresses.Length; i++)
        {
            addresses[i] = AddressInShard(i % 16, (byte)(i / 16));
            cache.TryGetAccount(addresses[i], out _);
        }

        cache.Reset();

        foreach (Address address in addresses) cache.TryGetAccount(address, out _);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < addresses.Length; i++)
            {
                Assert.That(provider.Reads[addresses[i]], Is.EqualTo(2), $"address {i}");
            }
        }
    }

    // A fill whose state read started before an eviction of its account must not be cached after it, whether or not
    // the account existed and whether or not a fresh lookup has cached the new account in the meantime.
    [Test]
    public void Fill_that_overlaps_an_eviction_is_not_cached(
        [Values] Eviction eviction,
        [Values] bool existedBefore,
        [Values(0, 7, 15)] int shard,
        [Values] bool freshLookupBeforeResume) =>
        AssertFillOverlappingEvictionIsNotCached(eviction, existedBefore, shard, freshLookupBeforeResume);

    [Test]
    public void Fill_that_overlaps_an_eviction_is_not_cached_in_any_shard(
        [Values] Eviction eviction,
        [Range(0, 15)] int shard) =>
        AssertFillOverlappingEvictionIsNotCached(eviction, existedBefore: true, shard, freshLookupBeforeResume: false);

    // Two evictions during one read must still reject the fill: the counter must not come back to the fill's sample.
    [Test]
    public void Fill_that_overlaps_two_evictions_is_not_cached([Values] Eviction eviction) =>
        AssertFillOverlappingEvictionIsNotCached(eviction, existedBefore: true, shard: 7, freshLookupBeforeResume: false, evictions: 2);

    [Test]
    public void Absent_account_is_cached_as_empty_until_a_reset()
    {
        Address absent = AddressInShard(7);
        CountingReadOnlyStateProvider counting = new(new TestReadOnlyStateProvider());
        TxPool.AccountCache cache = new(counting);

        Read first = Lookup(cache, absent);
        Read second = Lookup(cache, absent);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(new Read(false, default)), "first lookup");
            Assert.That(second, Is.EqualTo(new Read(true, AccountStruct.TotallyEmpty)), "second lookup");
            Assert.That(counting.AccountReads(absent), Is.EqualTo(1), "reads before any eviction");
        }

        Evict(cache, Eviction.Removal, AddressInShard(7, 1));
        Read afterRemoval = Lookup(cache, absent);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterRemoval, Is.EqualTo(new Read(true, AccountStruct.TotallyEmpty)), "lookup after removing another account of its shard");
            Assert.That(counting.AccountReads(absent), Is.EqualTo(1), "reads after removing another account of its shard");
        }

        Evict(cache, Eviction.Reset);
        Read afterReset = Lookup(cache, absent);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterReset, Is.EqualTo(new Read(false, default)), "lookup after a reset");
            Assert.That(counting.AccountReads(absent), Is.EqualTo(2), "reads after a reset");
        }
    }

    // A fill is dropped only when a removal touches its shard while it reads; other shards and an empty list keep it.
    [TestCase(Removal.OtherShard, 1)]
    [TestCase(Removal.NoAddress, 1)]
    [TestCase(Removal.SameShard, 2)]
    public void Fill_is_kept_unless_a_removal_in_its_shard_overlaps_it(Removal removal, int expectedReads)
    {
        Address target = AddressInShard(3);
        TestReadOnlyStateProvider state = new();
        state.CreateAccount(target, BeforeEviction.Balance, BeforeEviction.Nonce);
        using PausingReadOnlyStateProvider pausing = new(state);
        CountingReadOnlyStateProvider counting = new(pausing);
        TxPool.AccountCache cache = new(counting);

        Address[] removed = removal switch
        {
            Removal.OtherShard => [AddressInShard(4)],
            Removal.SameShard => [AddressInShard(3, 1)],
            _ => [],
        };

        Task<Read> racing = pausing.StartPausedRead(target, () => Lookup(cache, target));
        Evict(cache, Eviction.Removal, removed);
        Read raced = pausing.ResumeAndJoin(racing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(raced, Is.EqualTo(new Read(true, BeforeEviction)), "racing lookup");
            Assert.That(Lookup(cache, target), Is.EqualTo(new Read(true, BeforeEviction)), "next lookup");
            Assert.That(counting.AccountReads(target), Is.EqualTo(expectedReads), "reads after the next lookup");
        }
    }

    private static void AssertFillOverlappingEvictionIsNotCached(
        Eviction eviction, bool existedBefore, int shard, bool freshLookupBeforeResume, int evictions = 1)
    {
        Address target = AddressInShard(shard);
        TestReadOnlyStateProvider state = new();
        if (existedBefore) state.CreateAccount(target, BeforeEviction.Balance, BeforeEviction.Nonce);
        using PausingReadOnlyStateProvider pausing = new(state);
        CountingReadOnlyStateProvider counting = new(pausing);
        TxPool.AccountCache cache = new(counting);

        // The racing lookup has read the account as it was before the eviction and waits to publish it.
        Task<Read> racing = pausing.StartPausedRead(target, () => Lookup(cache, target));
        state.CreateAccount(target, AfterEviction.Balance, AfterEviction.Nonce);
        // The held account is first in a two-shard removal list, so these cases catch a removal that advances only
        // the last listed shard.
        for (int i = 0; i < evictions; i++) Evict(cache, eviction, target, AddressInShard((shard + 8) % 16, 9));
        Read? fresh = freshLookupBeforeResume ? Lookup(cache, target) : null;
        Read raced = pausing.ResumeAndJoin(racing);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(raced, Is.EqualTo(new Read(existedBefore, existedBefore ? BeforeEviction : default)), "racing lookup");
            if (fresh is not null) Assert.That(fresh, Is.EqualTo(new Read(true, AfterEviction)), "fresh lookup before the racing one resumed");
            Assert.That(Lookup(cache, target), Is.EqualTo(new Read(true, AfterEviction)), "first lookup after the race");
            Assert.That(counting.AccountReads(target), Is.EqualTo(2), "reads after the first lookup");
            Assert.That(Lookup(cache, target), Is.EqualTo(new Read(true, AfterEviction)), "second lookup after the race");
            Assert.That(counting.AccountReads(target), Is.EqualTo(2), "reads after the second lookup");
        }
    }

    // Addresses spread evenly over the shards, so a cache holds exactly its capacity of them.
    [TestCase(0, TxPool.AccountCache.MinCapacity, TestName = "Holds_the_smallest_capacity_when_given_less")]
    [TestCase(40_000, 40_000, TestName = "Holds_the_capacity_it_is_given")]
    public void Second_lookup_of_as_many_accounts_as_the_capacity_reads_no_state(int capacity, int accounts)
    {
        CountingAccounts provider = new();
        TxPool.AccountCache cache = new(provider, capacity);
        Address[] addresses = new Address[accounts];
        for (int i = 0; i < accounts; i++)
        {
            byte[] bytes = new byte[Address.Size];
            BinaryPrimitives.WriteInt32BigEndian(bytes, i + 1);
            bytes[^1] = (byte)(i % 16);
            addresses[i] = new Address(bytes);
        }

        foreach (Address address in addresses) cache.TryGetAccount(address, out _);
        foreach (Address address in addresses) cache.TryGetAccount(address, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.Reads, Has.Count.EqualTo(accounts));
            Assert.That(provider.Reads.Values, Is.All.EqualTo(1));
        }
    }

    private static Read Lookup(TxPool.AccountCache cache, Address address) =>
        new(cache.TryGetAccount(address, out AccountStruct account), account);

    private static void Evict(TxPool.AccountCache cache, Eviction eviction, params Address[] addresses)
    {
        if (eviction == Eviction.Reset)
        {
            cache.Reset();
            return;
        }

        using ArrayPoolList<AddressAsKey> changed = new(addresses.Length);
        foreach (Address address in addresses) changed.Add(address);
        cache.RemoveAccounts(changed);
    }

    // The low nibble of the last byte picks the cache shard.
    private static Address AddressInShard(int shard, byte id = 0)
    {
        byte[] bytes = new byte[Address.Size];
        bytes[0] = 2;
        bytes[1] = id;
        bytes[^1] = (byte)shard;
        return new Address(bytes);
    }

    /// <summary>A lookup's result: the returned flag and the whole account, printed in full when an assertion fails.</summary>
    private readonly record struct Read(bool Exists, AccountStruct Account)
    {
        public override string ToString() =>
            $"({Exists}, nonce {Account.Nonce}, balance {Account.Balance}, storage {Account.StorageRoot}, code {Account.CodeHash})";
    }

    private sealed class CountingAccounts : IAccountStateProvider
    {
        public Dictionary<AddressAsKey, int> Reads { get; } = [];

        public bool TryGetAccount(Address address, out AccountStruct account)
        {
            Reads[address] = Reads.GetValueOrDefault(address) + 1;
            account = AccountStruct.TotallyEmpty;
            return true;
        }
    }
}
