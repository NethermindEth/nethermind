// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Reflection;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Test.Builders;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp.Eip7928;
using NUnit.Framework;
using CoreCollectionExtensions = Nethermind.Core.Collections.CollectionExtensions;

namespace Nethermind.Core.Test.BlockAccessLists;

[TestFixture]
public class BlockAccessListItemCountTests
{
    [Test]
    public void ItemCount_empty_is_zero()
    {
        GeneratedBlockAccessList bal = new();
        Assert.That(bal.ItemCount, Is.EqualTo(0));
    }

    [Test]
    public void ItemCount_one_account_read_only_counts_account()
    {
        BlockAccessListAtIndex slice = new() { Index = 0 };
        slice.AddAccountRead(TestItem.AddressA);

        GeneratedBlockAccessList bal = new();
        bal.Merge(slice);

        Assert.That(bal.ItemCount, Is.EqualTo(1));
    }

    public static IEnumerable<TestCaseData> SingleMutationCases()
    {
        // Item count is 1 per account + 1 per storage change + 1 per storage read (matches
        // ReadOnlyBlockAccessList.ItemCount and what BlockValidator.ValidateBlockLevelAccessListSize consumes).
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s => s.AddBalanceChange(TestItem.AddressA, before: UInt256.Zero, after: (UInt256)100)),
            1).SetName("ItemCount_balance_change_counts_only_account");
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s => s.AddNonceChange(TestItem.AddressA, 0, 1)),
            1).SetName("ItemCount_nonce_change_counts_only_account");
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s => s.AddCodeChange(TestItem.AddressA, before: Array.Empty<byte>(), after: new byte[] { 0x60 })),
            1).SetName("ItemCount_code_change_counts_only_account");
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s => s.AddStorageChange(TestItem.AddressA, 1, before: UInt256.Zero, after: (UInt256)42)),
            2).SetName("ItemCount_storage_change_counts_account_plus_slot");
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s => s.AddStorageRead(TestItem.AddressA, 1)),
            2).SetName("ItemCount_storage_read_counts_account_plus_slot");
    }

    [TestCaseSource(nameof(SingleMutationCases))]
    public void ItemCount_after_single_mutation(Action<BlockAccessListAtIndex> mutate, int expected)
    {
        BlockAccessListAtIndex slice = new() { Index = 0 };
        mutate(slice);

        GeneratedBlockAccessList bal = new();
        bal.Merge(slice);

        Assert.That(bal.ItemCount, Is.EqualTo(expected));
    }

    [Test]
    public void ItemCount_combines_storage_changes_and_reads_across_accounts()
    {
        BlockAccessListAtIndex slice = new() { Index = 0 };
        slice.AddStorageChange(TestItem.AddressA, 1, before: UInt256.Zero, after: (UInt256)42);
        slice.AddStorageRead(TestItem.AddressA, 2);
        slice.AddBalanceChange(TestItem.AddressB, before: UInt256.Zero, after: (UInt256)1);
        slice.AddStorageRead(TestItem.AddressB, 7);
        slice.AddStorageRead(TestItem.AddressB, 7);
        slice.AddStorageRead(new StorageCell(TestItem.AddressA, 1));
        slice.AddStorageRead(new StorageCell(TestItem.AddressA, 2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slice.GetAccountChanges(TestItem.AddressA)!.StorageReads, Is.EquivalentTo(new UInt256[] { 2 }));
            Assert.That(slice.GetAccountChanges(TestItem.AddressB)!.StorageReads, Is.EquivalentTo(new UInt256[] { 7 }));
        }

        GeneratedBlockAccessList bal = new();
        bal.Merge(slice);

        // A: account + storage change + storage read = 3; B: account + storage read = 2.
        Assert.That(bal.ItemCount, Is.EqualTo(5));
    }

    /// <summary>
    /// BAL instances are reused across blocks via <see cref="GeneratedBlockAccessList.Reset"/>;
    /// the next block's <c>ItemCount</c> must report a fresh count, never the stale prior one.
    /// </summary>
    [Test]
    public void ItemCount_reflects_reuse_across_blocks_through_Reset([Values] bool reuseSlice)
    {
        BlockAccessListAtIndex sliceBlock1 = new() { Index = 0 };
        sliceBlock1.AddStorageRead(TestItem.AddressA, 1);
        sliceBlock1.AddStorageRead(TestItem.AddressA, 2);

        GeneratedBlockAccessList bal = new();
        bal.Merge(sliceBlock1);
        Assert.That(bal.ItemCount, Is.EqualTo(3), "block 1: 1 account + 2 storage reads");

        bal.Reset();

        BlockAccessListAtIndex sliceBlock2;
        if (reuseSlice)
        {
            sliceBlock1.Clear();
            sliceBlock2 = sliceBlock1;
            sliceBlock2.AddStorageRead(TestItem.AddressA, 99);
            sliceBlock2.Clear();
        }
        else
        {
            sliceBlock2 = new() { Index = 0 };
        }
        sliceBlock2.AddStorageRead(TestItem.AddressB, 1);
        sliceBlock2.AddStorageRead(TestItem.AddressB, 2);
        sliceBlock2.AddStorageRead(TestItem.AddressB, 3);
        sliceBlock2.AddStorageRead(TestItem.AddressB, 4);
        bal.Merge(sliceBlock2);

        Assert.That(bal.ItemCount, Is.EqualTo(5),
            "block 2: 1 account + 4 storage reads, no carryover from block 1");
    }

    public static IEnumerable<TestCaseData> CountNewItemsCases()
    {
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s => s.AddAccountRead(TestItem.AddressA)),
            0).SetName("CountNewItems_existing_account_read_adds_nothing");
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s => s.AddAccountRead(TestItem.AddressC)),
            1).SetName("CountNewItems_new_account_adds_one");
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s =>
            {
                s.AddStorageRead(TestItem.AddressA, 1);
                s.AddStorageRead(TestItem.AddressA, 2);
                s.AddStorageChange(TestItem.AddressB, 7, before: UInt256.Zero, after: UInt256.One);
            }),
            0).SetName("CountNewItems_existing_keys_add_nothing_whether_read_or_written");
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s =>
            {
                s.AddStorageRead(TestItem.AddressA, 3);
                s.AddStorageChange(TestItem.AddressA, 4, before: UInt256.Zero, after: UInt256.One);
                s.AddStorageRead(TestItem.AddressA, 4);
            }),
            2).SetName("CountNewItems_new_keys_of_existing_account_count_once_each");
        yield return new TestCaseData(
            (Action<BlockAccessListAtIndex>)(static s =>
            {
                s.AddStorageChange(TestItem.AddressC, 1, before: UInt256.Zero, after: UInt256.One);
                s.AddStorageRead(TestItem.AddressC, 1);
                s.AddStorageRead(TestItem.AddressC, 2);
                s.AddBalanceChange(TestItem.AddressD, before: UInt256.Zero, after: UInt256.One);
            }),
            4).SetName("CountNewItems_new_accounts_count_with_their_keys");
    }

    [TestCaseSource(nameof(CountNewItemsCases))]
    public void CountNewItems_matches_the_item_count_a_merge_adds(Action<BlockAccessListAtIndex> mutate, int expected)
    {
        BlockAccessListAtIndex first = new() { Index = 1 };
        first.AddStorageRead(TestItem.AddressA, 1);
        first.AddStorageChange(TestItem.AddressA, 2, before: UInt256.Zero, after: UInt256.One);
        first.AddStorageRead(TestItem.AddressB, 7);
        GeneratedBlockAccessList bal = new();
        bal.Merge(first);
        int before = bal.ItemCount;

        BlockAccessListAtIndex next = new() { Index = 2 };
        mutate(next);
        int counted = bal.CountNewItems(next);

        byte[] beforeRejection = BlockAccessListDecoder.EncodeToBytes(bal);
        bool rejected = !bal.TryMergeWithinBudget(next, counted - 1, out _);
        byte[] afterRejection = BlockAccessListDecoder.EncodeToBytes(bal);
        bool exactFit = bal.TryMergeWithinBudget(next, counted, out int exactItems);
        GeneratedBlockAccessList withRoom = new();
        withRoom.Merge(first);
        bool fitsWithRoom = withRoom.TryMergeWithinBudget(next, long.MaxValue, out int added);
        GeneratedBlockAccessList reference = new();
        reference.Merge(first);
        reference.Merge(next);
        byte[] expectedBytes = BlockAccessListDecoder.EncodeToBytes(reference);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejected, Is.True);
            Assert.That(afterRejection, Is.EqualTo(beforeRejection));
            Assert.That(exactFit, Is.True);
            Assert.That(fitsWithRoom, Is.True);
            Assert.That(added, Is.EqualTo(expected));
            Assert.That(exactItems, Is.EqualTo(expected));
            Assert.That(counted, Is.EqualTo(expected));
            Assert.That(bal.ItemCount - before, Is.EqualTo(counted));
            Assert.That(BlockAccessListDecoder.EncodeToBytes(bal), Is.EqualTo(expectedBytes));
            Assert.That(BlockAccessListDecoder.EncodeToBytes(withRoom), Is.EqualTo(expectedBytes));
        }
    }

    [Test]
    public void Merge_appends_changes_of_an_account_and_slot_written_in_several_slices()
    {
        GeneratedBlockAccessList bal = new();
        BlockAccessListAtIndex first = new() { Index = 1 };
        first.AddBalanceChange(TestItem.AddressA, before: UInt256.Zero, after: (UInt256)10);
        first.AddStorageRead(TestItem.AddressA, 1);
        bal.Merge(first);
        for (uint index = 2; index <= 3; index++)
        {
            BlockAccessListAtIndex next = new() { Index = index };
            next.AddBalanceChange(TestItem.AddressA, before: (UInt256)(10 * (index - 1)), after: (UInt256)(10 * index));
            next.AddStorageChange(TestItem.AddressA, 1, before: (UInt256)(index - 1), after: (UInt256)index);
            bal.Merge(next);
        }

        GeneratedAccountChanges account = bal.GetAccountChanges(TestItem.AddressA)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(account.BalanceChanges, Is.EqualTo(new BalanceChange[] { new(1, 10), new(2, 20), new(3, 30) }));
            Assert.That(account.TryGetSlotChanges(1, out GeneratedSlotChanges? slot), Is.True);
            Assert.That(slot!.Changes, Is.EqualTo(new StorageChange[] { new(2, 2), new(3, 3) }));
            Assert.That(account.StorageReads, Is.Empty);
            Assert.That(bal.ItemCount, Is.EqualTo(2));
        }
    }

    [Test]
    public void Reset_trims_oversized_account_dictionary()
    {
        const int OversizedCapacity = CoreCollectionExtensions.DefaultTrimAboveCapacity + 1;

        GeneratedBlockAccessList bal = new();
        object accountChanges = typeof(GeneratedBlockAccessList).GetField(
            "_accountChanges",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bal)!;
        MethodInfo ensureCapacity = accountChanges.GetType().GetMethod(
            nameof(Dictionary<,>.EnsureCapacity),
            [typeof(int)])!;
        PropertyInfo capacity = accountChanges.GetType().GetProperty(nameof(Dictionary<,>.Capacity))!;
        ensureCapacity.Invoke(accountChanges, [OversizedCapacity]);
        int capacityBeforeReset = (int)capacity.GetValue(accountChanges)!;

        bal.Reset();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capacityBeforeReset, Is.GreaterThan(CoreCollectionExtensions.DefaultTrimAboveCapacity));
            Assert.That(capacity.GetValue(accountChanges), Is.GreaterThan(0));
            Assert.That(capacity.GetValue(accountChanges), Is.LessThan(capacityBeforeReset));
        }
    }

    /// <summary>
    /// <see cref="ReadOnlyBlockAccessList.ItemCount"/> is set at construction by the
    /// RLP decoder (which already walked every entry to validate ordering) and is immutable
    /// thereafter. The validator's size check reads it on the suggested-block side, so the
    /// stored value must match the underlying wire shape.
    /// </summary>
    [Test]
    public void ReadOnlyItemCount_set_at_construction_and_immutable()
    {
        ReadOnlyAccountChanges a = Build.An.AccountChanges
            .WithAddress(TestItem.AddressA)
            .WithStorageReads((UInt256)1, (UInt256)2)
            .TestObject;
        ReadOnlyAccountChanges b = Build.An.AccountChanges
            .WithAddress(TestItem.AddressB)
            .WithBalanceChanges(new BalanceChange(0, 1))
            .TestObject;
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(a, b)
            .TestObject;

        Assert.That(bal.ItemCount, Is.EqualTo(4));
    }
}
