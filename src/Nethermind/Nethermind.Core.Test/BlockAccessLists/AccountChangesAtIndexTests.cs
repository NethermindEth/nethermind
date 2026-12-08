// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using NUnit.Framework;
using CoreCollectionExtensions = Nethermind.Core.Collections.CollectionExtensions;

namespace Nethermind.Core.Test.BlockAccessLists;

[TestFixture]
public class AccountChangesAtIndexTests
{
    [Test]
    public void Account_growth_and_reuse_preserve_distinct_read_sets([Values(1, 65)] int count)
    {
        BlockAccessListAtIndex slice = new();
        Address[] addresses = new Address[count];
        for (int i = 0; i < count; i++) addresses[i] = new Address(i.ToString("x40"));

        for (int round = 0; round < 2; round++)
        {
            for (int i = 0; i < count; i++)
                slice.AddStorageRead(addresses[i], (UInt256)(100 * round + i));

            Assert.That(slice.AccountCount, Is.EqualTo(count));
            for (int i = 0; i < count; i++)
            {
                AccountChangesAtIndex account = slice.GetAccountChanges(addresses[i])!;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(account.Address, Is.EqualTo(addresses[i]));
                    Assert.That(account.StorageReads, Is.EquivalentTo(new UInt256[] { (UInt256)(100 * round + i) }));
                    Assert.That(account.StorageChanges, Is.Empty);
                }
            }
            slice.Clear();
        }
    }

    /// <remarks>
    /// Nonce changes move between three accounts, so each resolves through the last slot, the previous slot and the map;
    /// the second round, after a clear that pools the entries, gives the accounts the order the first round did not.
    /// A read-only lookup of the next account before each change moves the slots as well, as a nonce increment does.
    /// </remarks>
    [Test]
    public void Changes_alternating_between_accounts_reach_each_accounts_entry()
    {
        BlockAccessListAtIndex slice = new();
        Address[] accounts = [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC];
        int[][] rounds = [[0, 1, 0, 2, 1, 2, 0], [2, 0, 2, 1, 0, 1, 2]];
        foreach (int[] order in rounds)
        {
            // Each account starts from its own nonce, so an entry shared by two accounts keeps the wrong prestate.
            ulong[] nonces = [100, 200, 300];
            foreach (int account in order)
            {
                Address next = accounts[(account + 1) % accounts.Length];
                Assert.That(slice.GetAccountChanges(next)?.Address, Is.EqualTo(slice.HasAccount(next) ? next : null));
                nonces[account]++;
                slice.AddNonceChange(accounts[account], nonces[account] - 1, nonces[account]);
            }

            // The entries the slice lists, which the block access list is built from.
            Assert.That(slice.AccountChanges.Select(static changes => (changes.Address, changes.PreTxNonce, changes.NonceChange?.Value)),
                Is.EquivalentTo(accounts.Select((account, i) => (account, (ulong?)(100UL * (ulong)(i + 1)), (ulong?)nonces[i]))));
            slice.Clear();
        }
    }

    [Test]
    public void Storage_changes_list_only_changed_slots_among_those_holding_a_prestate()
    {
        BlockAccessListAtIndex slice = new();
        slice.AddStorageChange(TestItem.AddressA, (UInt256)1, before: UInt256.Zero, after: (UInt256)5);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)2, before: (UInt256)7, after: (UInt256)8);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)2, before: (UInt256)8, after: (UInt256)7);
        AccountChangesAtIndex account = slice.GetAccountChanges(TestItem.AddressA)!;
        account.SeedPreTxStorage((UInt256)3, (UInt256)9);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.StorageChangeCount, Is.EqualTo(1));
            Assert.That(account.StorageChanges.Select(static change => change.Key), Is.EqualTo(new[] { (UInt256)1 }));
            Assert.That(account.StorageChanges[(UInt256)1], Is.EqualTo(new StorageChange(0, (UInt256)5)));
            Assert.That(account.HasStorageChange((UInt256)2), Is.False);
            Assert.That(account.StorageReads, Does.Contain((UInt256)2));
            Assert.That(account.TryGetPreTxStorage((UInt256)2, out UInt256 written), Is.True);
            Assert.That(written, Is.EqualTo((UInt256)7));
            Assert.That(account.TryGetPreTxStorage((UInt256)3, out UInt256 seeded), Is.True);
            Assert.That(seeded, Is.EqualTo((UInt256)9));
        }

        account.ClearStorageChanges();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.StorageChangeCount, Is.Zero);
            Assert.That(account.StorageChanges, Is.Empty);
            Assert.That(account.TryGetPreTxStorage((UInt256)1, out UInt256 cleared), Is.True);
            Assert.That(cleared, Is.EqualTo(UInt256.Zero));
        }
    }

    /// <remarks>
    /// Each slot is read as an SSTORE reads it before its write: a changing write leaves it out of the reads, also when
    /// another read comes between them or an earlier read is already in the set; a write back to the prestate, no write
    /// or a reverted write leave it in.
    /// </remarks>
    [Test]
    public void Unchecked_reads_list_only_slots_their_writes_do_not_change()
    {
        BlockAccessListAtIndex slice = new();
        AccountChangesAtIndex account = slice.RecordReadAndGet(TestItem.AddressA);
        account.AddStorageReadUnchecked((UInt256)1);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)1, before: UInt256.Zero, after: (UInt256)5);
        account.AddStorageReadUnchecked((UInt256)2);
        account.AddStorageReadUnchecked((UInt256)3);
        account.AddStorageReadUnchecked((UInt256)4);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)3, before: UInt256.Zero, after: (UInt256)5);
        account.AddStorageRead((UInt256)5);
        account.AddStorageReadUnchecked((UInt256)5);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)5, before: UInt256.Zero, after: (UInt256)5);
        account.AddStorageReadUnchecked((UInt256)6);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)6, before: UInt256.Zero, after: (UInt256)5);
        account.AddStorageReadUnchecked((UInt256)9);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)6, before: (UInt256)5, after: UInt256.Zero);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)8, before: UInt256.Zero, after: (UInt256)5);
        account.AddStorageReadUnchecked((UInt256)8);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)8, before: (UInt256)5, after: UInt256.Zero);
        int snapshot = slice.TakeSnapshot();
        account.AddStorageReadUnchecked((UInt256)7);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)7, before: UInt256.Zero, after: (UInt256)5);
        slice.Restore(snapshot);
        account.AddStorageReadUnchecked((UInt256)10);
        // On an account with no change yet, nothing else takes the earlier read out of the set.
        AccountChangesAtIndex other = slice.RecordReadAndGet(TestItem.AddressB);
        other.AddStorageRead((UInt256)1);
        other.AddStorageReadUnchecked((UInt256)1);
        slice.AddStorageChange(TestItem.AddressB, (UInt256)1, before: UInt256.Zero, after: (UInt256)5);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.StorageReads, Is.EquivalentTo(new UInt256[] { 2, 4, 6, 7, 8, 9, 10 }));
            Assert.That(account.StorageChanges.Select(static change => change.Key), Is.EquivalentTo(new UInt256[] { 1, 3, 5 }));
            Assert.That(other.StorageReads, Is.Empty);
        }

        AccountChangesAtIndex held = slice.RecordReadAndGet(TestItem.AddressC);
        held.AddStorageReadUnchecked((UInt256)11);
        slice.Clear();
        AccountChangesAtIndex reused = slice.RecordReadAndGet(TestItem.AddressD);
        Assert.That(reused, Is.SameAs(held));
        Assert.That(reused.StorageReads, Is.Empty);
    }

    /// <remarks>A caller may keep the set <see cref="AccountChangesAtIndex.StorageReads"/> returns, so later reads must reach it.</remarks>
    [Test]
    public void Unchecked_reads_reach_a_read_set_already_handed_out()
    {
        BlockAccessListAtIndex slice = new();
        AccountChangesAtIndex account = slice.RecordReadAndGet(TestItem.AddressA);
        HashSet<UInt256> reads = account.StorageReads;
        account.AddStorageReadUnchecked((UInt256)1);
        Assert.That(reads, Is.EquivalentTo(new UInt256[] { 1 }));

        slice.AddStorageChange(TestItem.AddressA, (UInt256)1, before: UInt256.Zero, after: (UInt256)5);
        Assert.That(reads, Is.Empty);
    }

    /// <remarks>Each write passes a hint that misses, points at another slot's record, or is the one the last write left.</remarks>
    [Test]
    public void Storage_writes_reach_their_slot_whatever_the_hint([Values(-1, 0, 1, 1000)] int start)
    {
        BlockAccessListAtIndex slice = new();
        int[] hints = [start, start, start];
        for (int round = 1; round <= 3; round++)
        {
            for (int slot = 0; slot < hints.Length; slot++)
                slice.AddStorageChange(TestItem.AddressA, (UInt256)slot, (UInt256)(10 * (round - 1) + slot), (UInt256)(10 * round + slot), ref hints[slot]);
            Assert.That(hints, Is.EqualTo(new[] { 0, 1, 2 }));
        }

        AccountChangesAtIndex account = slice.GetAccountChanges(TestItem.AddressA)!;
        using (Assert.EnterMultipleScope())
        {
            for (int slot = 0; slot < hints.Length; slot++)
            {
                Assert.That(account.StorageChanges[(UInt256)slot], Is.EqualTo(new StorageChange(0, (UInt256)(30 + slot))));
                Assert.That(account.TryGetPreTxStorage((UInt256)slot, out UInt256 preTx), Is.True);
                Assert.That(preTx, Is.EqualTo((UInt256)slot));
            }
        }
    }

    /// <remarks>Repeated and interleaved writes resolve their slot through the last-slot shortcut and through the index.
    /// A slot that shares slot 1's low limb must miss the shortcut on its full key.</remarks>
    [Test]
    public void Interleaved_writes_keep_each_slots_prestate_and_latest_value()
    {
        UInt256 sameLowLimb = new(1, 1, 0, 0);
        BlockAccessListAtIndex slice = new();
        slice.AddStorageChange(TestItem.AddressA, (UInt256)1, before: (UInt256)10, after: (UInt256)11);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)1, before: (UInt256)11, after: (UInt256)12);
        slice.AddStorageChange(TestItem.AddressA, sameLowLimb, before: (UInt256)30, after: (UInt256)31);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)2, before: (UInt256)20, after: (UInt256)21);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)1, before: (UInt256)12, after: (UInt256)13);
        slice.AddStorageChange(TestItem.AddressA, (UInt256)2, before: (UInt256)21, after: (UInt256)22);
        AccountChangesAtIndex account = slice.GetAccountChanges(TestItem.AddressA)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.StorageChanges[(UInt256)1].Value, Is.EqualTo((UInt256)13));
            Assert.That(account.StorageChanges[(UInt256)2].Value, Is.EqualTo((UInt256)22));
            Assert.That(account.TryGetPreTxStorage((UInt256)1, out UInt256 first), Is.True);
            Assert.That(first, Is.EqualTo((UInt256)10));
            Assert.That(account.TryGetPreTxStorage((UInt256)2, out UInt256 second), Is.True);
            Assert.That(second, Is.EqualTo((UInt256)20));
            Assert.That(account.StorageChanges[sameLowLimb].Value, Is.EqualTo((UInt256)31));
            Assert.That(account.TryGetPreTxStorage(sameLowLimb, out UInt256 third), Is.True);
            Assert.That(third, Is.EqualTo((UInt256)30));
        }
    }

    [Test]
    public void Clear_trims_oversized_account_changes_before_pooling()
    {
        const int EntryCount = CoreCollectionExtensions.DefaultTrimAboveCapacity + 1;

        BlockAccessListAtIndex blockAccessList = new();
        AccountChangesAtIndex accountChanges = blockAccessList.RecordReadAndGet(TestItem.AddressA);
        StorageChange storageChange = new(0, UInt256.One);
        for (int i = 0; i < EntryCount; i++)
        {
            UInt256 slot = (UInt256)i;
            accountChanges.SetStorageChange(slot, storageChange);
            accountChanges.AddStorageRead(slot);
            accountChanges.SeedPreTxStorage(slot, UInt256.One);
        }

        int changesCapacityBeforeClear = accountChanges.StorageChanges.Capacity;
        int slotIndexCapacityBeforeClear = accountChanges.StorageSlotIndexCapacity;
        int readsCapacityBeforeClear = accountChanges.StorageReads.Capacity;

        blockAccessList.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockAccessList.AccountCount, Is.Zero);
            Assert.That(accountChanges.StorageChanges, Is.Empty);
            Assert.That(accountChanges.StorageChanges.Capacity, Is.GreaterThan(0));
            Assert.That(accountChanges.StorageChanges.Capacity, Is.LessThan(changesCapacityBeforeClear));
            Assert.That(accountChanges.StorageSlotIndexCapacity, Is.LessThan(slotIndexCapacityBeforeClear));
            Assert.That(accountChanges.StorageReads, Is.Empty);
            Assert.That(accountChanges.StorageReads.Capacity, Is.GreaterThan(0));
            Assert.That(accountChanges.StorageReads.Capacity, Is.LessThan(readsCapacityBeforeClear));
        }

        AccountChangesAtIndex reused = blockAccessList.RecordReadAndGet(TestItem.AddressB);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reused, Is.SameAs(accountChanges));
            Assert.That(reused.Address, Is.EqualTo(TestItem.AddressB));
        }

        // The reused entry holds no prestate from its previous account: the first write captures it, later ones keep it.
        Assert.That(reused.TryGetPreTxStorage(UInt256.Zero, out _), Is.False);
        blockAccessList.AddStorageChange(TestItem.AddressB, UInt256.Zero, before: 77, after: 1);
        blockAccessList.AddStorageChange(TestItem.AddressB, UInt256.Zero, before: 1, after: 99);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reused.TryGetPreTxStorage(UInt256.Zero, out UInt256 original), Is.True);
            Assert.That(original, Is.EqualTo((UInt256)77));
            Assert.That(reused.StorageChanges[UInt256.Zero].Value, Is.EqualTo((UInt256)99));
        }
    }

    [Test]
    public void Clear_trims_a_grown_read_set_that_removals_emptied()
    {
        const int EntryCount = CoreCollectionExtensions.DefaultTrimAboveCapacity + 1;

        BlockAccessListAtIndex blockAccessList = new();
        AccountChangesAtIndex accountChanges = blockAccessList.RecordReadAndGet(TestItem.AddressA);
        for (int i = 0; i < EntryCount; i++) accountChanges.AddStorageRead((UInt256)i);
        for (int i = 0; i < EntryCount; i++) accountChanges.RemoveStorageRead((UInt256)i);

        int readsCapacityBeforeClear = accountChanges.StorageReads.Capacity;

        blockAccessList.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accountChanges.StorageReads, Is.Empty);
            Assert.That(accountChanges.StorageReads.Capacity, Is.LessThan(readsCapacityBeforeClear));
        }
    }
}
