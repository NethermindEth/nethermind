// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Evm.State;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.ZkEvm.Test;

public class TracedAccessSlotStoreTests
{
    private static readonly Address Contract = new("0x00000000000000000000000000000000000000c0");
    private static readonly StorageCell Cell = new(Contract, 1);
    private static readonly StorageCell OtherCell = new(Contract, 2);
    private static readonly UInt256 TrieValue = 7;

    public enum Scenario { NewValue, SameValue, AfterClear, OtherReadThenSameValue, OtherReadThenNewValue, TwoNewValues, NewValueThenOriginal }

    /// <summary>
    /// SSTOREs through <see cref="IGuestSlotStore"/> must read the same values, leave the same storage and record the same
    /// block access list as through <see cref="IWorldState.Get"/>, <see cref="IWorldState.GetOriginal"/> and
    /// <see cref="IWorldState.Set(in StorageCell, in UInt256, in UInt256)"/>.
    /// </summary>
    [Test]
    public void Slot_store_store_matches_get_and_set([Values] Scenario scenario, [Values] bool parallel, [Values] bool generating)
    {
        UInt256[] newValues = scenario switch
        {
            Scenario.SameValue or Scenario.OtherReadThenSameValue => [TrieValue],
            Scenario.TwoNewValues => [5, 9],
            Scenario.NewValueThenOriginal => [5, TrieValue],
            _ => [5],
        };

        (TracedAccessWorldState expected, GuestWorldState expectedGuest, IDisposable expectedScope) = CreateState(parallel, generating);
        (TracedAccessWorldState actual, GuestWorldState actualGuest, IDisposable actualScope) = CreateState(parallel, generating);
        using (expectedScope)
        using (actualScope)
        {
            Prepare(expected, scenario);
            Prepare(actual, scenario);
            List<(UInt256 Current, UInt256 Original)> expectedReads = [];
            List<(UInt256 Current, UInt256 Original)> actualReads = [];
            List<int> slots = [];
            IGuestSlotStore slotStore = actual;
            foreach (UInt256 newValue in newValues)
            {
                expected.Get(in Cell, out UInt256 expectedCurrent);
                expected.GetOriginal(in Cell, out UInt256 expectedOriginal);
                expectedReads.Add((expectedCurrent, expectedOriginal));
                // As the SSTORE handler, write only a changed value.
                if (expectedCurrent != newValue) expected.Set(in Cell, in newValue, in expectedCurrent);

                int slot = slotStore.ReadForStore(in Cell, out UInt256 actualCurrent, out UInt256 actualOriginal);
                actualReads.Add((actualCurrent, actualOriginal));
                slots.Add(slot);
                if (actualCurrent != newValue) slotStore.WriteAt(slot, in Cell, in actualCurrent, in newValue);
            }

            expectedGuest.Get(in Cell, out UInt256 expectedStored);
            actualGuest.Get(in Cell, out UInt256 actualStored);
            AccountChangesAtIndex? expectedChanges = expected.GetGeneratingBlockAccessList()?.GetAccountChanges(Contract);
            AccountChangesAtIndex? actualChanges = actual.GetGeneratingBlockAccessList()?.GetAccountChanges(Contract);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actualReads, Is.EqualTo(expectedReads), "current and original");
                Assert.That(slots.All(slot => slot >= 0), Is.EqualTo(!parallel), "slot store used");
                Assert.That(actualStored, Is.EqualTo(expectedStored), "stored");
                Assert.That(actualChanges is null, Is.EqualTo(expectedChanges is null), "account listed");
                Assert.That(actualChanges is null, Is.EqualTo(!generating), "account listed only while generating");
                if (expectedChanges is not null && actualChanges is not null)
                {
                    Assert.That(actualChanges.StorageChanges.ToArray(), Is.EqualTo(expectedChanges.StorageChanges.ToArray()), "storage changes");
                    Assert.That(actualChanges.StorageReads, Is.EquivalentTo(expectedChanges.StorageReads), "storage reads");
                    Assert.That(actualChanges.TryGetPreTxStorage(in Cell.Index, out UInt256 actualPreTx), Is.EqualTo(expectedChanges.TryGetPreTxStorage(in Cell.Index, out UInt256 expectedPreTx)), "prestate seeded");
                    Assert.That(actualPreTx, Is.EqualTo(expectedPreTx), "prestate");
                }
            }
        }
    }

    /// <summary>
    /// A slot the block read before reads its current value without recording the read again, and the block access list
    /// still holds the read once.
    /// </summary>
    [Test]
    public void Repeated_block_read_reads_current_value_and_lists_one_read()
    {
        (TracedAccessWorldState state, _, IDisposable scope) = CreateState(parallel: false, generating: true);
        using (scope)
        {
            state.Get(in Cell, out UInt256 first);
            state.Get(in OtherCell, out _);
            state.Get(in Cell, out UInt256 again);
            state.Get(in OtherCell, out _);
            IGuestSlotStore slotStore = state;
            int slot = slotStore.ReadForStore(in OtherCell, out UInt256 current, out _);
            slotStore.WriteAt(slot, in OtherCell, in current, 5);
            state.Get(in OtherCell, out UInt256 written);
            state.Get(in Cell, out _);
            state.Get(in OtherCell, out UInt256 writtenAgain);

            AccountChangesAtIndex changes = state.GetGeneratingBlockAccessList()!.GetAccountChanges(Contract)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first, Is.EqualTo(TrieValue));
                Assert.That(again, Is.EqualTo(TrieValue), "read again");
                Assert.That(written, Is.EqualTo((UInt256)5), "read after a write");
                Assert.That(writtenAgain, Is.EqualTo((UInt256)5), "read again after a write");
                Assert.That(changes.StorageReads, Is.EquivalentTo(new[] { Cell.Index }), "the written slot is a change, not a read");
                Assert.That(changes.StorageChanges.Select(static change => change.Key), Is.EquivalentTo(new[] { OtherCell.Index }), "the written slot");
            }
        }
    }

    /// <summary>
    /// A later transaction's slice skips the reads of slots an earlier transaction read, also of a slot whose write was
    /// reverted, and the merged block access list still lists each read once.
    /// </summary>
    [Test]
    public void Later_transaction_skips_block_reads_and_merged_list_keeps_them()
    {
        (TracedAccessWorldState state, _, IDisposable scope) = CreateState(parallel: false, generating: true);
        using (scope)
        {
            GeneratedBlockAccessList generated = new();
            state.Get(in Cell, out _);
            Snapshot snapshot = state.TakeSnapshot();
            IGuestSlotStore slotStore = state;
            int slot = slotStore.ReadForStore(in OtherCell, out UInt256 current, out _);
            slotStore.WriteAt(slot, in OtherCell, in current, 5);
            state.Restore(snapshot);
            generated.Merge(state.GetGeneratingBlockAccessList()!);
            state.Clear();
            state.IncrementIndex();

            state.Get(in Cell, out UInt256 cellAgain);
            state.Get(in OtherCell, out UInt256 otherAgain);
            AccountChangesAtIndex? secondSlice = state.GetGeneratingBlockAccessList()!.GetAccountChanges(Contract);
            generated.Merge(state.GetGeneratingBlockAccessList()!);

            GeneratedAccountChanges changes = generated.GetAccountChanges(Contract)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cellAgain, Is.EqualTo(TrieValue), "read again");
                Assert.That(otherAgain, Is.EqualTo(TrieValue), "read again after a reverted write");
                Assert.That(secondSlice?.StorageReads ?? [], Is.Empty, "second transaction's reads");
                Assert.That(changes.StorageReads, Is.EquivalentTo(new[] { Cell.Index, OtherCell.Index }), "merged reads");
                Assert.That(changes.StorageChanges, Is.Empty, "merged changes");
            }
        }
    }

    /// <summary>An SSTORE that first touches the cell growing the guest's slot table reads the cell's value.</summary>
    [Test]
    public void Store_read_of_cell_that_grows_slot_table_reads_value()
    {
        (TracedAccessWorldState state, _, IDisposable scope) = CreateState(parallel: false, generating: true);
        using (scope)
        {
            for (ulong i = 0; i < 8_192; i++) state.Get(new StorageCell(Contract, 1_000 + i), out _);
            StorageCell next = new(Contract, 1_000_000);
            ((IGuestSlotStore)state).ReadForStore(in next, out UInt256 current, out _);
            Assert.That(current, Is.EqualTo(TrieValue));
        }
    }

    /// <summary>An SSTORE of the same value to a slot an earlier transaction read records no read.</summary>
    [Test]
    public void Later_transaction_store_read_skips_block_read()
    {
        (TracedAccessWorldState state, _, IDisposable scope) = CreateState(parallel: false, generating: true);
        using (scope)
        {
            state.Get(in Cell, out _);
            state.Clear();
            state.IncrementIndex();
            // An SSTORE of the same value: no write follows that could hide a second read.
            ((IGuestSlotStore)state).ReadForStore(in Cell, out _, out _);
            Assert.That(state.GetGeneratingBlockAccessList()!.GetAccountChanges(Contract)?.StorageReads ?? [], Is.Empty);
        }
    }

    /// <summary>A slot read through the traced state keeps its trie value as its original across a storage clear.</summary>
    [Test]
    public void Read_slot_keeps_original_across_clear()
    {
        (TracedAccessWorldState state, _, IDisposable scope) = CreateState(parallel: false, generating: true);
        using (scope)
        {
            state.Get(in Cell, out _);
            state.ClearStorage(Contract);
            state.GetOriginal(in Cell, out UInt256 original);
            Assert.That(original, Is.EqualTo(TrieValue));
        }
    }

    private static void Prepare(TracedAccessWorldState state, Scenario scenario)
    {
        if (scenario is not (Scenario.AfterClear or Scenario.OtherReadThenSameValue or Scenario.OtherReadThenNewValue)) return;

        // A read of another slot moves the last read cell away from the stored one; before a clear it also lets the clear
        // find storage to clear, and leaves the stored cell unloaded before it.
        state.Get(in OtherCell, out _);
        if (scenario == Scenario.AfterClear) state.ClearStorage(Contract);
    }

    private static (TracedAccessWorldState State, GuestWorldState Guest, IDisposable Scope) CreateState(bool parallel, bool generating)
    {
        IWorldStateScopeProvider.IStorageTree storage = Substitute.For<IWorldStateScopeProvider.IStorageTree>();
        storage.When(tree => tree.Get(in Arg.Any<UInt256>(), out Arg.Any<UInt256>())).Do(call => call[1] = TrieValue);
        GuestWorldState guest = new(GuestStorageOriginalsTests.HashFreeScopeProvider(storage));
        TracedAccessWorldState state = new(guest, parallel);
        if (generating) state.SetGeneratingBlockAccessList(new());
        IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        if (generating) state.SetIndex(0);
        return (state, guest, scope);
    }
}
