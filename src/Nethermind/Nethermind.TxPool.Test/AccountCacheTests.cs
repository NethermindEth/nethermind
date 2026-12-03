// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Collections;
using NUnit.Framework;

namespace Nethermind.TxPool.Test;

[TestFixture, Parallelizable(ParallelScope.All)]
public class AccountCacheTests
{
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
