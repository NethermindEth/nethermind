// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Resettables;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Specs.Forks;
using Nethermind.Logging;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.State;
using Nethermind.Evm.Tracing.State;
using NSubstitute;
using NUnit.Framework;
using CoreCollectionExtensions = Nethermind.Core.Collections.CollectionExtensions;

namespace Nethermind.Store.Test;

[TestFixture(false)]
[TestFixture(true)]
[Parallelizable(ParallelScope.All)]
public partial class StorageProviderTests(bool useFlat)
{
    private static readonly ILogManager LogManager = LimboLogs.Instance;

    private bool UseFlat => useFlat;

    /// <summary>The test corpus is byte arrays; storage now takes words.</summary>
    private UInt256 Value(int index) => new(_values[index], isBigEndian: true);

    private readonly byte[][] _values =
    [
        [0],
        [1],
        [2],
        [3],
        [4],
        [5],
        [6],
        [7],
        [8],
        [9],
        [10],
        [11],
        [12],
    ];

    [Test]
    public void Mixed_storage_deletes_updates_and_inserts_survive_persistence()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(TestItem.AddressA, 100);
            for (uint slot = 1; slot <= 3; slot++)
                provider.Set(new StorageCell(TestItem.AddressA, slot), (UInt256)(slot + 6));
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            provider.Set(new StorageCell(TestItem.AddressA, 1), UInt256.Zero);
            provider.Set(new StorageCell(TestItem.AddressA, 2), UInt256.Zero);
            provider.Set(new StorageCell(TestItem.AddressA, 3), (UInt256)10);
            provider.Set(new StorageCell(TestItem.AddressA, 4), (UInt256)11);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(1);
            baseBlock = Build.A.BlockHeader.WithNumber(1).WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            uint[] expected = [0, 0, 10, 11];
            using (Assert.EnterMultipleScope())
            {
                for (uint slot = 1; slot <= expected.Length; slot++)
                {
                    provider.Get(new StorageCell(TestItem.AddressA, slot), out UInt256 value);
                    Assert.That(value, Is.EqualTo((UInt256)expected[slot - 1]), $"slot {slot}");
                }
            }
        }
    }

    [Test]
    public void Commit_after_reverting_the_only_clear_drops_the_previous_rounds_slots()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 5);
        provider.Set(cell, 7);
        provider.Commit(Osaka.Instance);
        provider.Get(cell, out _);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);
        provider.Restore(snapshot);
        provider.Commit(Osaka.Instance);

        Snapshot before = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);
        Snapshot after = provider.TakeSnapshot();

        Assert.That(after.StorageSnapshot.PersistentStorageSnapshot,
            Is.EqualTo(before.StorageSnapshot.PersistentStorageSnapshot + 1));
    }

    [Test]
    public void Restoring_a_nested_clear_reenables_journalling_of_the_original_slot()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        using IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(ctx.Address1, 1);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        StorageCell cell = new(ctx.Address1, 5);
        provider.Set(cell, 7);
        provider.Commit(Osaka.Instance);
        Snapshot start = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);
        provider.Get(cell, out _);
        int before = provider.TakeSnapshot().StorageSnapshot.PersistentStorageSnapshot;
        provider.ClearStorage(ctx.Address1);
        Assert.That(provider.TakeSnapshot().StorageSnapshot.PersistentStorageSnapshot, Is.EqualTo(before + 1));
        provider.Restore(start);
        provider.Get(cell, out _);
        before = provider.TakeSnapshot().StorageSnapshot.PersistentStorageSnapshot;
        provider.ClearStorage(ctx.Address1);
        Assert.That(provider.TakeSnapshot().StorageSnapshot.PersistentStorageSnapshot, Is.EqualTo(before + 2));
    }

    [Test]
    public void Repeated_clear_of_zero_reads_journals_only_the_clear_marker()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        using IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(ctx.Address1, 1);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);
        for (uint i = 0; i < 128; i++) provider.Get(new StorageCell(ctx.Address1, i), out _);

        Snapshot before = provider.TakeSnapshot();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            provider.ClearStorage(ctx.Address1);
            Snapshot after = provider.TakeSnapshot();
            Assert.That(after.StorageSnapshot.PersistentStorageSnapshot,
                Is.EqualTo(before.StorageSnapshot.PersistentStorageSnapshot + 1));
            provider.Restore(before);
        }

        provider.GetOriginal(new StorageCell(ctx.Address1, 1), out UInt256 original);
        Assert.That(original, Is.EqualTo(UInt256.Zero));
    }

    [Test]
    public void Restored_rewrite_of_the_last_written_cell_reads_the_value_before_it()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        StorageCell other = new(ctx.Address1, 2);
        provider.Set(cell, 1);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.Set(cell, 2);
        provider.Restore(snapshot);

        provider.Get(cell, out UInt256 afterRestore);
        provider.Set(other, 3);
        provider.Set(cell, 4);
        provider.Get(cell, out UInt256 rewritten);
        Assert.That((afterRestore, rewritten), Is.EqualTo(((UInt256)1, (UInt256)4)));
    }

    [Test]
    public void Alternating_mapping_reads_survive_collisions_writes_and_restore([Values(0, 1, 4)] int stride)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        (StorageCell a, StorageCell b) = ReadAlternatingMappingSlots(ctx, provider, stride);

        // A bucket hit returns before the last-read memo moves; a collision disables the buckets.
        provider.Get(a, out _);
        object lastStorage = GetPrivateField(provider._persistentStorageProvider, "_lastStorage");
        Assert.That(GetPrivateField(lastStorage, "_lastReadIndex"), Is.EqualTo(stride == 1 ? b.Index : a.Index));

        Snapshot snapshot = provider.TakeSnapshot();
        provider.Set(a, 33);
        provider.Get(a, out UInt256 updated);
        provider.Restore(snapshot);
        provider.Get(b, out _);
        provider.Get(a, out UInt256 restored);
        Assert.That((updated, restored), Is.EqualTo(((UInt256)33, (UInt256)11)));
    }

    [Test]
    public void Alternating_mapping_reads_do_not_survive_a_commit_without_roots([Values] bool write)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        (StorageCell a, StorageCell b) = ReadAlternatingMappingSlots(ctx, provider, stride: 1);
        if (write) provider.Set(a, 33);
        provider.Commit(Frontier.Instance, commitRoots: false);

        provider.Get(b, out _);
        provider.Get(a, out UInt256 current);
        provider.GetOriginal(a, out UInt256 original);
        UInt256 expected = write ? 33u : 11u;
        Assert.That((current, original), Is.EqualTo((expected, expected)));
    }

    /// <summary>Reads two mapping-like slots in turn until both fill their read buckets.</summary>
    /// <remarks>Stride 1 puts the slots in different buckets; strides 0 and 4 make them collide.</remarks>
    private static (StorageCell A, StorageCell B) ReadAlternatingMappingSlots(Context ctx, WorldState provider, int stride)
    {
        StorageCell a = new(ctx.Address1, new UInt256(1, 0, 0, 1));
        StorageCell b = new(ctx.Address1, new UInt256((ulong)stride + 1, 0, 0, 2));
        provider.Set(a, 11);
        provider.Set(b, 22);
        provider.Commit(Frontier.Instance);
        provider.TakeSnapshot(newTransactionStart: true);

        for (int i = 0; i < 3; i++)
        {
            provider.Get(a, out UInt256 first);
            provider.Get(b, out UInt256 second);
            Assert.That((first, second), Is.EqualTo(((UInt256)11, (UInt256)22)));
        }

        return (a, b);
    }

    [Test]
    public void Original_of_the_last_written_cell_is_its_value_at_the_transaction_start([Values(0, 127, 128)] int otherSlots)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        for (int i = 0; i < otherSlots; i++) provider.Set(new StorageCell(ctx.Address2, (UInt256)(uint)i), 1);
        StorageCell cell = new(ctx.Address1, 1);
        // As an SSTORE does: the current value before the original, which the first read captures.
        provider.Get(cell, out _);
        provider.Set(cell, 1);
        provider.TakeSnapshot(newTransactionStart: true);
        provider.Get(cell, out _);
        provider.GetOriginal(cell, out UInt256 beforeWrite);
        provider.Set(cell, 2);
        provider.Set(cell, 3);

        provider.Get(cell, out UInt256 current);
        provider.GetOriginal(cell, out UInt256 afterWrites);
        Assert.That((beforeWrite, afterWrites, current), Is.EqualTo(((UInt256)1, (UInt256)1, (UInt256)3)));
    }

    /// <summary>A read that found no journal entry must not hide one that a restore and a later write put back at the same journal length.</summary>
    [Test]
    public void Original_after_a_restore_and_rewrite_is_read_from_the_journal()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        Snapshot beforeWrites = provider.TakeSnapshot();
        provider.Set(new StorageCell(ctx.Address1, 2), 1);
        provider.TakeSnapshot(newTransactionStart: true);
        provider.Get(cell, out _);
        provider.Restore(beforeWrites);
        provider.Set(cell, 5);
        provider.TakeSnapshot(newTransactionStart: true);

        provider.GetOriginal(cell, out UInt256 original);
        Assert.That(original, Is.EqualTo((UInt256)5));
    }

    /// <summary>The original after a clear journalled by an earlier transaction of the same journal is the cleared value.</summary>
    /// <remarks>The clear journals the slot's zero without a filter mark, so the read takes the filter's fast path.</remarks>
    [Test]
    public void Original_after_a_journalled_clear_is_zero()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        provider.Set(cell, 7);
        provider.Commit(Frontier.Instance);
        provider.Get(cell, out _);
        provider.ClearStorage(ctx.Address1);
        provider.TakeSnapshot(newTransactionStart: true);

        provider.Get(cell, out UInt256 current);
        provider.GetOriginal(cell, out UInt256 original);
        Assert.That((current, original), Is.EqualTo((UInt256.Zero, UInt256.Zero)));
    }

    [Test]
    public void Committed_clear_restores_a_slot_rewritten_to_its_original_value()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        provider.Set(cell, 17);
        provider.Commit(Frontier.Instance);
        provider.Get(cell, out UInt256 original);
        provider.ClearStorage(ctx.Address1);
        provider.Set(cell, original);
        ReadCollectingStorageTracer tracer = new();

        provider.Commit(Frontier.Instance, tracer);
        provider.Get(cell, out UInt256 committed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(committed, Is.EqualTo((UInt256)17), "the clear must not discard the restoring write");
            Assert.That(tracer.Clears, Is.EqualTo(new[] { ctx.Address1 }));
            Assert.That(tracer.Restores, Has.Count.EqualTo(1));
            Assert.That(tracer.Restores[0].Cell, Is.EqualTo(cell));
            Assert.That(tracer.Restores[0].Value, Is.EqualTo(new byte[] { 17 }));
            Assert.That(tracer.Changes, Is.Empty, "ordinary storage tracers still receive only net changes");
        }
    }

    [Test]
    public void Cancelled_storage_reporting_does_not_leak_clears_into_the_next_commit([Values] bool cancelOnRead)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        provider.Set(cell, 17);
        provider.Commit(Frontier.Instance);
        provider.ClearStorage(ctx.Address1);
        StorageCell readCell = new(ctx.Address2, 1);
        provider.Get(readCell, out _);
        provider.GetOriginal(readCell, out _);
        ReadCollectingStorageTracer cancelled = new() { CancelOnClear = !cancelOnRead, CancelOnRead = cancelOnRead };

        Assert.Throws<OperationCanceledException>(() => provider.Commit(Frontier.Instance, cancelled));
        provider.Set(cell, 19);
        ReadCollectingStorageTracer next = new();
        provider.Commit(Frontier.Instance, next);

        Assert.That(next.Clears, Is.Empty);
    }

    [Test]
    public void Cancelled_storage_reporting_does_not_leak_changes_into_the_next_commit()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cancelledCell = new(ctx.Address1, 1);
        StorageCell nextCell = new(ctx.Address1, 2);
        provider.Set(cancelledCell, 17);
        ReadCollectingStorageTracer cancelled = new() { CancelOnChange = true };

        Assert.Throws<OperationCanceledException>(() => provider.Commit(Frontier.Instance, cancelled));
        provider.Set(nextCell, 19);
        ReadCollectingStorageTracer next = new();
        provider.Commit(Frontier.Instance, next);

        Assert.That(next.Changes.ConvertAll(static change => change.Cell), Is.EqualTo(new[] { nextCell }));
    }

    [Test]
    public void Empty_commit_restore()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        provider.Commit(Frontier.Instance);
        provider.Restore(Snapshot.Empty);
    }

    private WorldState BuildStorageProvider(Context ctx) => ctx.StateProvider;

    /// <summary>A write must be visible to a later read of the same cell, in the same and in later transactions.</summary>
    /// <remarks>Reads consult the write journal only for contracts known to have journaled a write. This pins
    /// that gate: were it ever to answer false for a contract that has written, reads would fall through to
    /// the committed tree value and silently lose the write.</remarks>

    [Test]
    public void Write_is_visible_to_later_reads_of_the_same_contract()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);

        StorageCell written = new(ctx.Address1, (UInt256)1);
        StorageCell untouched = new(ctx.Address1, (UInt256)2);
        StorageCell otherContract = new(ctx.Address2, (UInt256)1);

        provider.Set(in written, (UInt256)1);
        provider.Set(in otherContract, (UInt256)2);
        provider.Commit(Frontier.Instance);

        provider.Set(in written, (UInt256)3);

        using (Assert.EnterMultipleScope())
        {
            provider.Get(in written, out UInt256 sameTransaction);
            Assert.That(sameTransaction, Is.EqualTo((UInt256)3), "same transaction");
            provider.Get(in untouched, out UInt256 neverWritten);
            Assert.That(neverWritten, Is.EqualTo(UInt256.Zero), "never written");
            provider.Get(in otherContract, out UInt256 committed);
            Assert.That(committed, Is.EqualTo((UInt256)2), "other contract, committed");
        }

        provider.Commit(Frontier.Instance);

        provider.Get(in written, out UInt256 afterCommit);
        Assert.That(afterCommit, Is.EqualTo((UInt256)3), "after commit");
    }

    /// <summary>A write must stay visible while the contract goes on reading its other slots.</summary>
    /// <remarks>The journal gate filters on the slot: 513 shares slot 1's filter bit, 2 and 65 do not.</remarks>
    [Test]
    public void Write_is_visible_between_reads_of_other_slots_of_the_contract([Values(2, 65, 513)] int otherSlot)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);

        StorageCell written = new(ctx.Address1, (UInt256)1);
        StorageCell other = new(ctx.Address1, (UInt256)otherSlot);

        provider.Set(in written, (UInt256)1);
        provider.Set(in other, (UInt256)4);
        provider.Commit(Frontier.Instance);

        provider.Set(in written, (UInt256)3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, other), Is.EqualTo((UInt256)4), "other slot before");
            Assert.That(ReadSlot(provider, written), Is.EqualTo((UInt256)3), "written slot");
            Assert.That(ReadSlot(provider, other), Is.EqualTo((UInt256)4), "other slot after");
        }
    }

    /// <summary>A clear must hide committed values from slots the journal filter never marked, until it is reverted.</summary>
    /// <remarks><c>ClearSlot</c> journals zeros without a mark, so the cleared slot map, not the probe, answers slots 2 and 65; 513 shares slot 1's filter bit.</remarks>
    [Test]
    public void Clear_is_visible_to_reads_of_slots_outside_the_journal_filter([Values(2, 65, 513)] int otherSlot)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);

        StorageCell written = new(ctx.Address1, (UInt256)1);
        StorageCell other = new(ctx.Address1, (UInt256)otherSlot);

        provider.Set(in other, (UInt256)4);
        provider.Commit(Frontier.Instance);

        Assert.That(ReadSlot(provider, other), Is.EqualTo((UInt256)4), "precondition: committed value");
        provider.Set(in written, (UInt256)3);
        Snapshot beforeClear = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, other), Is.EqualTo(UInt256.Zero), "other slot after clear");
            Assert.That(ReadSlot(provider, written), Is.EqualTo(UInt256.Zero), "written slot after clear");
        }

        provider.Restore(beforeClear);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, other), Is.EqualTo((UInt256)4), "other slot after revert");
            Assert.That(ReadSlot(provider, written), Is.EqualTo((UInt256)3), "written slot after revert");
        }
    }

    /// <summary>A contract that never wrote in this block must read its committed values even while another
    /// contract's writes sit in the journal.</summary>
    /// <remarks>This is the branch the journal gate adds: the read-only contract is seeded in a completed
    /// block, so reopening the committed root rents its state afresh with the flag genuinely false — a
    /// same-block seed would have marked it and kept the reads on the journal-probe path.</remarks>
    [Test]
    public void Write_to_one_contract_does_not_disturb_another()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);

        StorageCell seeded = new(ctx.Address2, (UInt256)7);
        StorageCell absent = new(ctx.Address2, (UInt256)8);

        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(ctx.Address1, 1);
            provider.CreateAccount(ctx.Address2, 1);
            provider.Set(in seeded, (UInt256)2);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            // Address1 writes, so the journal is non-empty, but nothing in it belongs to Address2.
            provider.Set(new StorageCell(ctx.Address1, (UInt256)1), (UInt256)1);

            using (Assert.EnterMultipleScope())
            {
                provider.Get(in seeded, out UInt256 seededValue);
                Assert.That(seededValue, Is.EqualTo((UInt256)2));
                provider.Get(in absent, out UInt256 absentValue);
                Assert.That(absentValue, Is.EqualTo(UInt256.Zero));
            }
        }
    }

    [Test]
    public void Storage_access_after_scope_disposal_throws()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell storageCell = new(ctx.Address1, UInt256.Zero);
        IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        scope.Dispose();

        Assert.That(
            () => provider.Set(in storageCell, new UInt256(_values[1], isBigEndian: true)),
            Throws.InvalidOperationException);

        using IDisposable nextScope = provider.BeginScope(IWorldState.PreGenesis);
        provider.Get(in storageCell, out UInt256 storageValue1);
        Assert.That(storageValue1.IsZero, Is.True);
    }

    [Test]
    public void Oversized_per_contract_state_dictionary_is_trimmed_on_reset([Values(1_024, 16_384)] int changeCount)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        for (int i = 0; i < changeCount; i++)
        {
            provider.Set(new StorageCell(ctx.Address1, (UInt256)i), new UInt256(_values[1], isBigEndian: true));
        }

        provider.Commit(Frontier.Instance);
        object blockChange = GetBlockChange(provider, ctx.Address1);
        int capacityBeforeReset = GetCapacity(blockChange);

        // Exercise the pool's reset while we still own the state; returned objects can be rented by background work.
        blockChange.GetType().GetMethod(nameof(provider.Reset))!.Invoke(blockChange, [512]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capacityBeforeReset, Is.GreaterThan(512));
            Assert.That(GetCapacity(blockChange), Is.GreaterThan(0));
            Assert.That(GetCapacity(blockChange), Is.LessThan(capacityBeforeReset));
            Assert.That(((IDictionary)GetDictionary(blockChange)).Count, Is.Zero);
        }
    }

    [Test]
    public void Reset_trims_oversized_round_collections()
    {
        const int OversizedCapacity = CoreCollectionExtensions.DefaultTrimAboveCapacity + 1;

        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        object[] collections =
        [
            GetPrivateField(provider._stateProvider, "_intraTxCache"),
            GetPrivateField(provider._stateProvider, "_committedThisRound"),
            GetPrivateField(provider._stateProvider, "_nullAccountReads"),
            GetPrivateField(provider._persistentStorageProvider, "_originalValues"),
            GetPrivateField(provider._persistentStorageProvider, "_destroyedThisRound"),
        ];
        int[] capacitiesBeforeReset = new int[collections.Length];
        for (int i = 0; i < collections.Length; i++)
        {
            EnsureCapacity(collections[i], OversizedCapacity);
            capacitiesBeforeReset[i] = GetCollectionCapacity(collections[i]);
        }

        provider.Reset();

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < collections.Length; i++)
            {
                Assert.That(capacitiesBeforeReset[i], Is.GreaterThan(CoreCollectionExtensions.DefaultTrimAboveCapacity));
                Assert.That(GetCollectionCapacity(collections[i]), Is.GreaterThan(0));
                Assert.That(GetCollectionCapacity(collections[i]), Is.LessThan(capacitiesBeforeReset[i]));
            }
        }
    }

    [Test]
    public void Heavy_rounds_keep_the_originals_map_below_the_trim_limit()
    {
        const int SlotCount = CoreCollectionExtensions.DefaultTrimAboveCapacity * 2;
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        // Read first, so it is captured before the move and later served from the pooled map.
        StorageCell probe = new(ctx.Address1, UInt256.Zero);

        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(ctx.Address1, 1);
            provider.Set(in probe, (UInt256)7);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            int[] capacities = new int[2];
            for (int round = 0; round < capacities.Length; round++)
            {
                for (int i = 0; i < SlotCount; i++) provider.Get(new StorageCell(ctx.Address1, (UInt256)i), out _);
                provider.GetOriginal(in probe, out UInt256 original);
                Assert.That(original, Is.EqualTo((UInt256)7));

                provider.Commit(Frontier.Instance, new ReadCollectingStorageTracer());
                capacities[round] = GetCollectionCapacity(GetPrivateField(provider._persistentStorageProvider, "_originalValues"));
            }

            using (Assert.EnterMultipleScope())
            {
                // A map past the limit would have been trimmed back to DefaultTrimToCapacity and regrown next round.
                Assert.That(capacities[0], Is.GreaterThan(CoreCollectionExtensions.DefaultTrimToCapacity * 2));
                Assert.That(capacities[0], Is.LessThanOrEqualTo(CoreCollectionExtensions.DefaultTrimAboveCapacity));
                Assert.That(capacities[1], Is.EqualTo(capacities[0]));
            }
        }
    }

    [Test]
    public void Small_transactions_after_a_heavy_one_empty_the_round_caches_and_keep_insertion_order()
    {
        const int HeavyCount = 2_048;
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        using IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(ctx.Address1, 1);
        provider.CreateAccount(ctx.Address2, 1);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        provider.TakeSnapshot(newTransactionStart: true);
        for (int i = 0; i < HeavyCount; i++)
        {
            provider.Set(new StorageCell(ctx.Address1, (UInt256)i), UInt256.One);
            provider.CreateAccount(Address.FromNumber((UInt256)(i + 1)), UInt256.One);
        }

        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        ICollection accountCache = (ICollection)GetPrivateField(provider._stateProvider, "_intraTxCache");
        IDictionary storageCache = (IDictionary)GetPrivateField(provider._persistentStorageProvider, "_intraBlockCache");
        StorageCell[] cells =
        [
            new(ctx.Address1, (UInt256)HeavyCount),
            new(ctx.Address1, UInt256.Zero),
            new(ctx.Address1, (UInt256)(HeavyCount + 1)),
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetCollectionCapacity(accountCache), Is.GreaterThan(CoreCollectionExtensions.SparseClearCapacityDivisor * cells.Length * 2));
            Assert.That(GetCollectionCapacity(storageCache), Is.GreaterThan(CoreCollectionExtensions.SparseClearCapacityDivisor * cells.Length * 2));
        }

        for (int tx = 0; tx < cells.Length; tx++)
        {
            StorageCell[] written = [.. cells[tx..], .. cells[..tx]];
            provider.TakeSnapshot(newTransactionStart: true);
            foreach (StorageCell cell in written) provider.Set(in cell, (UInt256)(tx + 2));
            provider.AddToBalance(ctx.Address2, UInt256.One, Osaka.Instance);

            Assert.That(storageCache.Keys.Cast<StorageCell>(), Is.EqualTo(written));

            provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(accountCache.Count, Is.Zero);
                Assert.That(storageCache.Count, Is.Zero);
            }
        }

        provider.TakeSnapshot(newTransactionStart: true);
        using (Assert.EnterMultipleScope())
        {
            foreach (StorageCell cell in cells)
            {
                provider.Get(in cell, out UInt256 value);
                provider.GetOriginal(in cell, out UInt256 original);
                Assert.That(value, Is.EqualTo((UInt256)(cells.Length + 1)));
                Assert.That(original, Is.EqualTo((UInt256)(cells.Length + 1)));
            }

            Assert.That(provider.GetBalance(ctx.Address2), Is.EqualTo((UInt256)(cells.Length + 1)));
        }
    }

    [Test]
    public void Small_transaction_with_cleared_and_zeroed_cells_after_a_heavy_one_empties_the_round_caches()
    {
        const int HeavyCount = 2_048;
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        using IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(ctx.Address1, 1);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        provider.TakeSnapshot(newTransactionStart: true);
        for (int i = 0; i < HeavyCount; i++)
        {
            provider.Set(new StorageCell(ctx.Address1, (UInt256)i), UInt256.One);
            provider.CreateAccount(Address.FromNumber((UInt256)(i + 1)), UInt256.One);
        }

        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        ICollection accountCache = (ICollection)GetPrivateField(provider._stateProvider, "_intraTxCache");
        IDictionary storageCache = (IDictionary)GetPrivateField(provider._persistentStorageProvider, "_intraBlockCache");
        StorageCell zeroed = new(ctx.Address1, (UInt256)HeavyCount);
        StorageCell read = new(ctx.Address1, UInt256.Zero);

        provider.TakeSnapshot(newTransactionStart: true);
        provider.Set(in zeroed, (UInt256)5);
        provider.Set(in zeroed, UInt256.Zero);
        provider.Get(in read, out _);
        provider.ClearStorage(ctx.Address1);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accountCache.Count, Is.Zero);
            Assert.That(storageCache.Count, Is.Zero);
        }

        provider.TakeSnapshot(newTransactionStart: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, zeroed), Is.EqualTo(UInt256.Zero));
            Assert.That(ReadSlot(provider, read), Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void Transient_clear_keeps_the_older_slot_after_rollback([Values] bool indexBeforeRollback)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 1);
        provider.SetTransientState(first, 1);
        provider.ClearStorage(ctx.Address2); // Trigger indexing on the next clear.
        Snapshot snapshot = provider.TakeSnapshot();
        provider.SetTransientState(new StorageCell(ctx.Address1, 2), 2);
        if (indexBeforeRollback) provider.ClearStorage(ctx.Address1);
        provider.Restore(snapshot);

        provider.ClearStorage(ctx.Address1);

        provider.GetTransientState(first, out UInt256 value);
        Assert.That(value, Is.EqualTo(UInt256.Zero));
    }

    [Test]
    public void Reset_transient_drops_links_to_reused_journal_positions()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        provider.SetTransientState(new StorageCell(ctx.Address1, 1), 1);
        provider.ClearStorage(ctx.Address2); // Trigger indexing on the next clear.
        provider.ClearStorage(ctx.Address1);
        provider.ResetTransient();
        StorageCell other = new(ctx.Address2, 5);
        provider.SetTransientState(other, 5);

        provider.ClearStorage(ctx.Address1);
        provider.ClearStorage(ctx.Address1); // Exercise the new index after reset.

        provider.GetTransientState(other, out UInt256 value);
        Assert.That(value, Is.EqualTo((UInt256)5));
    }

    [Test]
    public void Transient_clear_tracks_addresses_after_a_reverted_slot_is_reused()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell kept = new(ctx.Address1, 1);
        StorageCell reverted = new(ctx.Address2, 2);
        StorageCell added = new(ctx.Address1, 3);
        provider.SetTransientState(kept, 1);
        provider.ClearStorage(ctx.Address2); // Trigger indexing on the next clear.
        Snapshot snapshot = provider.TakeSnapshot();
        provider.SetTransientState(reverted, 2);
        provider.ClearStorage(ctx.Address1);
        provider.Restore(snapshot);
        provider.SetTransientState(added, 3);
        provider.ClearStorage(ctx.Address2);
        provider.GetTransientState(kept, out UInt256 first);
        provider.GetTransientState(added, out UInt256 second);
        provider.ClearStorage(ctx.Address1);
        provider.GetTransientState(kept, out UInt256 clearedFirst);
        provider.GetTransientState(added, out UInt256 clearedSecond);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.EqualTo(UInt256.One));
            Assert.That(second, Is.EqualTo((UInt256)3));
            Assert.That(clearedFirst, Is.EqualTo(UInt256.Zero));
            Assert.That(clearedSecond, Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void Restored_call_that_grew_the_round_caches_past_the_trim_limit_leaves_them_trimmed()
    {
        const int Count = CoreCollectionExtensions.DefaultTrimAboveCapacity + 1_808;
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        using IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(ctx.Address1, 1);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        provider.TakeSnapshot(newTransactionStart: true);
        Snapshot beforeCall = provider.TakeSnapshot();
        for (int i = 0; i < Count; i++)
        {
            StorageCell cell = new(ctx.Address1, (UInt256)i);
            provider.Set(in cell, UInt256.One);
            provider.SetTransientState(in cell, UInt256.One);
            provider.CreateAccount(Address.FromNumber((UInt256)(i + 1)), UInt256.One);
        }

        provider.Restore(beforeCall);
        StorageCell kept = new(ctx.Address1, (UInt256)Count);
        provider.Set(in kept, UInt256.One);
        provider.SetTransientState(in kept, UInt256.One);
        provider.AddToBalance(ctx.Address1, UInt256.One, Osaka.Instance);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        object transientStorage = GetPrivateField(provider, "_transientStorageProvider");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetCollectionCapacity(GetPrivateField(provider._stateProvider, "_intraTxCache")), Is.LessThanOrEqualTo(CoreCollectionExtensions.DefaultTrimAboveCapacity));
            Assert.That(GetCollectionCapacity(GetPrivateField(provider._persistentStorageProvider, "_intraBlockCache")), Is.LessThanOrEqualTo(CoreCollectionExtensions.DefaultTrimAboveCapacity));
            Assert.That(GetCollectionCapacity(GetPrivateField(transientStorage, "_intraBlockCache")), Is.LessThanOrEqualTo(CoreCollectionExtensions.DefaultTrimAboveCapacity));
        }
    }

    [Test]
    public void Restored_call_that_grew_the_round_caches_leaves_no_freed_entries_to_enumerate()
    {
        const int Count = 2_048;
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        using IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(ctx.Address1, 1);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        provider.TakeSnapshot(newTransactionStart: true);
        Snapshot beforeCall = provider.TakeSnapshot();
        for (int i = 0; i < Count; i++)
        {
            StorageCell cell = new(ctx.Address1, (UInt256)i);
            provider.Set(in cell, UInt256.One);
            provider.SetTransientState(in cell, UInt256.One);
        }

        provider.Restore(beforeCall);
        StorageCell kept = new(ctx.Address1, (UInt256)Count);
        provider.Set(in kept, UInt256.One);
        provider.SetTransientState(in kept, UInt256.One);
        provider.Commit(Osaka.Instance, NullStateTracer.Instance, commitRoots: false);

        object transientStorage = GetPrivateField(provider, "_transientStorageProvider");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetEntriesInUse(GetPrivateField(provider._persistentStorageProvider, "_intraBlockCache")), Is.Zero);
            Assert.That(GetEntriesInUse(GetPrivateField(transientStorage, "_intraBlockCache")), Is.Zero);
        }

        provider.Get(in kept, out UInt256 value);
        Assert.That(value, Is.EqualTo(UInt256.One));
    }

    [Test]
    public void Large_map_pool_reuses_the_largest_nearby_map([Values] bool returnLargestFirst)
    {
        PersistentStorageProvider.LargeMapPool<UInt256, int> pool = new(UInt256Comparer.Instance, minRetainedCapacity: 1024);
        OptimizedDictionary<UInt256, int> smaller = new(1024, UInt256Comparer.Instance);
        OptimizedDictionary<UInt256, int> larger = new(2048, UInt256Comparer.Instance);
        OptimizedDictionary<UInt256, int> oversized = new(65536, UInt256Comparer.Instance);
        smaller.Add(UInt256.One, 7);
        larger.Add(UInt256.One, 9);

        pool.Return(returnLargestFirst ? larger : smaller);
        pool.Return(returnLargestFirst ? smaller : larger);
        pool.Return(oversized);

        OptimizedDictionary<UInt256, int> rented = pool.Rent(1024);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rented, Is.SameAs(larger));
            Assert.That(rented, Is.Empty);
            Assert.That(rented.Capacity, Is.InRange(2048, 4096));
        }

        rented.Add(UInt256.One, 11);
        pool.Return(rented);
        Assert.That(pool.Rent(1024), Is.SameAs(larger).And.Empty);
        Assert.That(pool.Rent(1024), Is.SameAs(smaller).And.Empty);
        Assert.That(pool.Rent(1024), Is.SameAs(oversized));
    }

    [Test]
    public void Large_map_pool_falls_back_to_best_fit_when_all_maps_are_oversized([Values] bool returnLargestFirst)
    {
        PersistentStorageProvider.LargeMapPool<UInt256, int> pool = new(UInt256Comparer.Instance, minRetainedCapacity: 1024);
        OptimizedDictionary<UInt256, int> smaller = new(16384, UInt256Comparer.Instance);
        OptimizedDictionary<UInt256, int> larger = new(65536, UInt256Comparer.Instance);
        pool.Return(returnLargestFirst ? larger : smaller);
        pool.Return(returnLargestFirst ? smaller : larger);

        Assert.That(pool.Rent(1024), Is.SameAs(smaller));
        Assert.That(pool.Rent(1024), Is.SameAs(larger));
    }

    [Test]
    public void Large_map_pool_does_not_exceed_its_retained_capacity_budget()
    {
        PersistentStorageProvider.LargeMapPool<UInt256, int> pool = new(UInt256Comparer.Instance, minRetainedCapacity: 1024);
        OptimizedDictionary<UInt256, int> first = new(65536, UInt256Comparer.Instance);
        int retainedCount = PersistentStorageProvider.LargeMapPool<UInt256, int>.MaxRetainedEntries / first.Capacity;
        OptimizedDictionary<UInt256, int>[] maps = new OptimizedDictionary<UInt256, int>[retainedCount + 1];
        maps[0] = first;
        for (int i = 1; i < maps.Length; i++) maps[i] = new(65536, UInt256Comparer.Instance);
        foreach (OptimizedDictionary<UInt256, int> map in maps) pool.Return(map);

        for (int i = 0; i < retainedCount; i++) Assert.That(pool.Rent(65536), Is.SameAs(maps[i]));
        Assert.That(pool.Rent(65536), Is.Not.SameAs(maps[^1]));
    }

    [Test]
    public void Large_map_pool_keeps_only_maps_it_can_rent_again()
    {
        PersistentStorageProvider.LargeMapPool<UInt256, int> pool = new(UInt256Comparer.Instance, minRetainedCapacity: 1024);
        OptimizedDictionary<UInt256, int> tooSmall = new(100, UInt256Comparer.Instance);
        OptimizedDictionary<UInt256, int> otherComparer = [with(2048)];
        OptimizedDictionary<UInt256, int> fitting = new(2048, UInt256Comparer.Instance);

        pool.Return(tooSmall);
        pool.Return(otherComparer);
        pool.Return(fitting);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pool.Rent(1), Is.SameAs(fitting));
            OptimizedDictionary<UInt256, int> fresh = pool.Rent(1);
            Assert.That(fresh, Is.Not.SameAs(tooSmall).And.Not.SameAs(otherComparer));
            Assert.That(fresh.Comparer, Is.SameAs(UInt256Comparer.Instance));
        }
    }

    /// <remarks>
    /// A change map that fills past 512 entries moves into a pooled large map. <paramref name="clearFirst"/> picks
    /// which map is parked when <c>ClearStorage</c> and its revert happen: the contract's own (grown before the clear)
    /// or the fresh one the clear starts (grown during it, after which the restored map grows as well). Writes reach
    /// the change map at commit and reads after a clear add to it, so the steps commit and read rather than only write.
    /// </remarks>
    [Test]
    public void Heavy_contract_map_survives_a_reverted_clear_and_resets_to_its_own_map([Values] bool clearFirst)
    {
        const int HeavyCount = 1_000;
        const int ClearedFrom = 5_000;
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);

        void Write(Address address, int from, int count, UInt256 value)
        {
            for (int i = from; i < from + count; i++) provider.Set(new StorageCell(address, (UInt256)i), value);
            provider.Commit(Frontier.Instance);
        }

        UInt256 Read(Address address, int index)
        {
            provider.Get(new StorageCell(address, (UInt256)index), out UInt256 value);
            return value;
        }

        int keptCount = clearFirst ? 10 : HeavyCount;
        Write(ctx.Address1, 0, keptCount, 1);
        Snapshot beforeClear = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);
        for (int i = ClearedFrom; i < ClearedFrom + HeavyCount; i++) Read(ctx.Address1, i);
        provider.Restore(beforeClear);
        if (clearFirst) Write(ctx.Address1, keptCount, HeavyCount, 3);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < keptCount; i++) Assert.That(Read(ctx.Address1, i), Is.EqualTo((UInt256)1));
            if (clearFirst)
            {
                for (int i = keptCount; i < keptCount + HeavyCount; i++) Assert.That(Read(ctx.Address1, i), Is.EqualTo((UInt256)3));
            }
        }

        object blockChange = GetBlockChange(provider, ctx.Address1);
        Assert.That(GetCapacity(blockChange), Is.GreaterThanOrEqualTo(HeavyCount), "the heavy contract should be on a large map");
        object parkedMap = GetPrivateField(blockChange, "_parked");
        Assert.That(parkedMap, Is.Not.Null, "moving into a large map parks the contract's own map");
        // Exercise the pool's reset while we still own the state; returned objects can be rented by background work.
        blockChange.GetType().GetMethod(nameof(provider.Reset))!.Invoke(blockChange, [PersistentStorageProvider.PooledDictionaryCapacity]);

        // The large maps are back in the pool; a heavy second contract can rent them.
        const int OtherFrom = 20_000;
        Write(ctx.Address2, OtherFrom, HeavyCount, 4);
        object otherMap = GetDictionary(GetBlockChange(provider, ctx.Address2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetDictionary(blockChange), Is.SameAs(parkedMap), "the contract is back on the map it parked");
            Assert.That(GetCapacity(blockChange), Is.LessThan(1_024));
            Assert.That(((IDictionary)GetDictionary(blockChange)).Count, Is.Zero);
            Assert.That(GetDictionary(blockChange), Is.Not.SameAs(otherMap));
            Assert.That(GetPrivateField(blockChange, "_spare"), Is.Not.SameAs(otherMap));
            Assert.That(GetPrivateField(blockChange, "_parked"), Is.Not.SameAs(otherMap));
            // A pooled map comes back empty, so the second contract sees none of the first one's slots.
            Assert.That(Read(ctx.Address2, 0), Is.EqualTo(UInt256.Zero));
            Assert.That(Read(ctx.Address2, OtherFrom), Is.EqualTo((UInt256)4));
        }
    }

    private static object GetBlockChange(WorldState provider, Address address)
    {
        FieldInfo storagesField = typeof(PersistentStorageProvider).GetField(
            "_storages",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        IDictionary storages = (IDictionary)storagesField.GetValue(provider._persistentStorageProvider)!;
        object contractState = storages[new AddressAsKey(address)]
            ?? throw new InvalidOperationException("Contract state was not created.");
        FieldInfo blockChangeField = contractState.GetType().GetField(
            "BlockChange",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        return blockChangeField.GetValue(contractState)!;
    }

    private static int GetCapacity(object collection)
    {
        object dictionary = GetDictionary(collection);
        return (int)dictionary.GetType().GetProperty(nameof(System.Collections.Generic.Dictionary<,>.Capacity))!.GetValue(dictionary)!;
    }

    private static object GetDictionary(object collection)
    {
        FieldInfo dictionaryField = collection.GetType().GetField(
            "_dictionary",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        return dictionaryField.GetValue(collection)!;
    }

    private static int GetEntriesInUse(object dictionary)
    {
        Type type = dictionary.GetType();
        FieldInfo countField = type.GetField("_count", BindingFlags.Instance | BindingFlags.NonPublic);
        while (countField is null)
        {
            type = type.BaseType!;
            countField = type.GetField("_count", BindingFlags.Instance | BindingFlags.NonPublic);
        }

        return (int)countField.GetValue(dictionary)!;
    }

    private static object GetPrivateField(object owner, string fieldName) =>
        owner.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static void EnsureCapacity(object collection, int capacity) =>
        collection.GetType().GetMethod(nameof(System.Collections.Generic.Dictionary<,>.EnsureCapacity), [typeof(int)])!.Invoke(collection, [capacity]);

    private static int GetCollectionCapacity(object collection) =>
        (int)collection.GetType().GetProperty(nameof(System.Collections.Generic.Dictionary<,>.Capacity))!.GetValue(collection)!;

    [Test]
    public void Same_address_same_index_different_values_restore([Range(-1, 2)] int snapshot)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        Snapshot[] snapshots = new Snapshot[4];
        snapshots[0] = provider.TakeSnapshot();
        for (int i = 1; i < snapshots.Length; i++)
        {
            provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[i], isBigEndian: true));
            snapshots[i] = provider.TakeSnapshot();
        }
        provider.Restore(snapshots[snapshot + 1]);

        provider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue2);
        Assert.That(storageValue2, Is.EqualTo(new UInt256(_values[snapshot + 1], isBigEndian: true)));
    }

    [Test]
    public void Keep_in_cache()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        provider.Commit(Frontier.Instance);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
        provider.Restore(Snapshot.EmptyPosition, -1, Snapshot.EmptyPosition);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
        provider.Restore(Snapshot.EmptyPosition, -1, Snapshot.EmptyPosition);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
        provider.Restore(Snapshot.EmptyPosition, -1, Snapshot.EmptyPosition);
        provider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue3);
        Assert.That(storageValue3, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));
    }

    /// <summary>A read-only transaction must not let its memo suppress the next transaction's capture.</summary>
    /// <remarks>
    /// Reads are answered from a memo of the last slot read, keyed partly on the originals round. A
    /// transaction that only reads writes no change, so nothing else drops that memo at commit — without the
    /// round in the key the next transaction would never record an original, and <c>GetOriginal</c> is what
    /// SSTORE meters against.
    /// </remarks>
    [Test]
    public void Read_only_transaction_does_not_suppress_the_next_original()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        provider.Set(cell, (UInt256)1);
        provider.Commit(Frontier.Instance);

        // A transaction that only reads: the second read is served from the memo, and committing it
        // changes nothing, so nothing invalidates that memo.
        provider.TakeSnapshot(newTransactionStart: true);
        provider.Get(cell, out UInt256 firstRead);
        Assert.That(firstRead, Is.EqualTo((UInt256)1));
        provider.Get(cell, out UInt256 memoizedRead);
        Assert.That(memoizedRead, Is.EqualTo((UInt256)1));
        provider.Commit(Frontier.Instance);

        // The next transaction must still capture its own original for the slot.
        provider.TakeSnapshot(newTransactionStart: true);
        provider.Get(cell, out UInt256 nextRead);
        Assert.That(nextRead, Is.EqualTo((UInt256)1));
        provider.GetOriginal(cell, out UInt256 nextOriginal);
        Assert.That(nextOriginal, Is.EqualTo((UInt256)1), "original for the new transaction");
    }

    /// <summary>A write to a just-read slot must win over the read memo.</summary>
    /// <remarks>The written cell is answered by the journal before <c>LoadFromTree</c> is reached, so this
    /// pins the ordering invariant the memo's safety rests on (journal first) rather than the memo itself —
    /// it passes with the memo deleted, and would fail only if that order were ever inverted.</remarks>
    [Test]
    public void Write_after_read_is_not_answered_from_the_read_memo()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        provider.Set(cell, (UInt256)1);
        provider.Commit(Frontier.Instance);

        provider.Get(cell, out UInt256 firstRead);
        Assert.That(firstRead, Is.EqualTo((UInt256)1));
        provider.Get(cell, out UInt256 memoizedRead);
        Assert.That(memoizedRead, Is.EqualTo((UInt256)1));

        provider.Set(cell, (UInt256)3);

        provider.Get(cell, out UInt256 afterWrite);
        Assert.That(afterWrite, Is.EqualTo((UInt256)3), "the write must win over the memo");
    }

    [Test]
    public void Reads_after_writes_in_later_transactions_see_the_journal([Values] bool discardSecondTransaction)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell slot1 = new(ctx.Address1, 1);
        StorageCell slot2 = new(ctx.Address1, 2);
        StorageCell other = new(ctx.Address2, 1);
        provider.Set(slot1, (UInt256)1);
        provider.Commit(Frontier.Instance);

        Assert.That(ReadSlot(provider, slot1), Is.EqualTo((UInt256)1), "precondition: tx1 committed slot 1");
        int beforeSlot2 = provider.TakeSnapshot().StorageSnapshot.PersistentStorageSnapshot;
        provider.Set(slot2, (UInt256)5);
        provider.Set(other, (UInt256)9);
        Assert.That(ReadSlot(provider, slot2), Is.EqualTo((UInt256)5), "a write in the same transaction is read back");
        provider.Restore(Snapshot.EmptyPosition, beforeSlot2, Snapshot.EmptyPosition);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, slot2), Is.EqualTo(UInt256.Zero), "the reverted write is gone");
            Assert.That(ReadSlot(provider, slot1), Is.EqualTo((UInt256)1), "the committed slot is unaffected by the revert");
        }
        if (discardSecondTransaction) provider.Reset(resetBlockChanges: false);
        else provider.Commit(Frontier.Instance);

        Assert.That(ReadSlot(provider, slot1), Is.EqualTo((UInt256)1), "precondition: tx3 starts from the committed slot");
        provider.Set(slot1, (UInt256)7);
        Assert.That(ReadSlot(provider, slot1), Is.EqualTo((UInt256)7), "a later transaction's write must win over the committed value");
        provider.Set(other, (UInt256)3);
        Assert.That(ReadSlot(provider, slot1), Is.EqualTo((UInt256)7), "still the journalled value after touching another contract");
        provider.Commit(Frontier.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, slot1), Is.EqualTo((UInt256)7), "the committed overwrite");
            Assert.That(ReadSlot(provider, slot2), Is.EqualTo(UInt256.Zero), "the reverted write never lands");
        }
    }

    private static UInt256 ReadSlot(WorldState provider, in StorageCell cell)
    {
        provider.Get(cell, out UInt256 value);
        return value;
    }

    [Test]
    public void Original_value_tracks_transaction_start_across_stacked_writes()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        // tx0: capture the block original (zero), then write; changes stay uncommitted (BuildUp stacking).
        provider.TakeSnapshot(newTransactionStart: true);
        provider.Get(cell, out _);
        provider.Set(cell, new UInt256(_values[1], isBigEndian: true));

        // tx1 stacks on tx0. Its original is the value entering tx1 (_values[1]) and must stay stable
        // across repeated same-slot writes (the case the removed chain walk resolved in O(N^2)).
        provider.TakeSnapshot(newTransactionStart: true);
        provider.GetOriginal(in cell, out UInt256 originalValue);
        Assert.That(originalValue, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));
        for (int i = 2; i <= 6; i++)
        {
            provider.Set(cell, new UInt256(_values[i], isBigEndian: true));
            provider.GetOriginal(in cell, out originalValue);
            Assert.That(originalValue, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));
        }

        // A revert within tx1 must leave the transaction original unchanged.
        int mid = provider.TakeSnapshot().StorageSnapshot.PersistentStorageSnapshot;
        provider.Set(cell, new UInt256(_values[7], isBigEndian: true));
        provider.Restore(Snapshot.EmptyPosition, mid, Snapshot.EmptyPosition);
        provider.GetOriginal(in cell, out originalValue);
        Assert.That(originalValue, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));
    }

    [Test]
    public void Storage_before_clear_is_the_value_at_the_start_of_the_stacked_transaction()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell written = new(ctx.Address1, 1);
        StorageCell untouched = new(ctx.Address1, 2);
        provider.Set(written, (UInt256)5);
        provider.Set(untouched, (UInt256)6);
        provider.Commit(Frontier.Instance);
        provider.CommitTree(0);

        provider.TakeSnapshot(newTransactionStart: true);
        provider.Set(written, (UInt256)7);
        provider.ClearStorage(ctx.Address1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeforeClear(provider, written), Is.EqualTo((true, (UInt256)5)), "tx0 wrote then cleared: its prestate");
            Assert.That(BeforeClear(provider, untouched), Is.EqualTo((true, (UInt256)6)), "tx0 cleared an unwritten slot: its prestate");
        }
        provider.Set(written, (UInt256)8);

        provider.TakeSnapshot(newTransactionStart: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeforeClear(provider, written), Is.EqualTo((false, UInt256.Zero)), "a clear by an earlier transaction is not this transaction's");
            Assert.That(BeforeClear(provider, untouched), Is.EqualTo((false, UInt256.Zero)));
        }
        provider.Set(written, (UInt256)9);

        provider.TakeSnapshot(newTransactionStart: true);
        Snapshot beforeClears = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);
        provider.Set(written, (UInt256)10);
        provider.ClearStorage(ctx.Address1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeforeClear(provider, written), Is.EqualTo((true, (UInt256)9)), "tx2 clears twice a slot tx1 wrote: tx1's value");
            Assert.That(BeforeClear(provider, untouched), Is.EqualTo((true, UInt256.Zero)), "tx0's clear is tx2's prestate");
        }

        provider.Restore(beforeClears);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BeforeClear(provider, written), Is.EqualTo((false, UInt256.Zero)), "a reverted clear is gone");
            Assert.That(ReadSlot(provider, written), Is.EqualTo((UInt256)9));
        }
    }

    [Test]
    public void Restoring_an_inner_storage_clear_preserves_the_outer_accounts_originals()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 1);
        StorageCell second = new(ctx.Address1, 200);
        StorageCell other = new(ctx.Address2, 1);
        provider.Set(first, 7);
        provider.Set(second, 8);
        provider.Set(other, 9);
        provider.Commit(Frontier.Instance);
        provider.Get(first, out _);
        provider.Get(second, out _);
        provider.Get(other, out _);

        Snapshot beforeOuter = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);
        Snapshot beforeInner = provider.TakeSnapshot();
        for (int i = 0; i < 2; i++)
        {
            provider.ClearStorage(ctx.Address2);
            provider.Restore(beforeInner);
            provider.GetOriginal(other, out UInt256 original);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(original, Is.EqualTo((UInt256)9));
                Assert.That(ReadSlot(provider, other), Is.EqualTo((UInt256)9));
                Assert.That(ReadSlot(provider, first), Is.EqualTo(UInt256.Zero));
            }
        }

        provider.Restore(beforeOuter);
        // An active clear makes GetOriginal consult the restored originals instead of the per-contract read cache.
        provider.ClearStorage(ctx.Address2);
        provider.GetOriginal(first, out UInt256 firstOriginal);
        provider.GetOriginal(second, out UInt256 secondOriginal);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstOriginal, Is.EqualTo((UInt256)7));
            Assert.That(secondOriginal, Is.EqualTo((UInt256)8));
            Assert.That(ReadSlot(provider, first), Is.EqualTo((UInt256)7));
            Assert.That(ReadSlot(provider, second), Is.EqualTo((UInt256)8));
        }
    }

    [Test]
    public void Restoring_empty_journals_reverses_nested_storage_clears_and_transient_writes()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        provider.Set(cell, 7);
        provider.Commit(Frontier.Instance);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);
        provider.Set(cell, 11);
        provider.ClearStorage(ctx.Address1);
        provider.Set(cell, 13);
        provider.SetTransientState(cell, 17);

        provider.Restore(snapshot);
        provider.GetTransientState(cell, out UInt256 transient);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, cell), Is.EqualTo((UInt256)7));
            Assert.That(transient, Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void Cached_slots_follow_writes_clears_and_reverts()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 0);
        StorageCell second = new(ctx.Address1, 15);
        StorageCell collision = new(ctx.Address1, new UInt256(15, 0, 0, 1));
        provider.Set(first, 7);
        provider.Set(second, 11);
        provider.Set(collision, 13);
        provider.Commit(Frontier.Instance);

        void AssertSlots(uint firstValue, uint secondValue, uint otherValue)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ReadSlot(provider, first), Is.EqualTo((UInt256)firstValue));
                Assert.That(ReadSlot(provider, second), Is.EqualTo((UInt256)secondValue));
                Assert.That(ReadSlot(provider, collision), Is.EqualTo((UInt256)otherValue));
            }
        }

        for (int i = 0; i < 3; i++) AssertSlots(7, 11, 13);
        provider.Set(second, 17);
        provider.Commit(Frontier.Instance);
        AssertSlots(7, 17, 13);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.ClearStorage(ctx.Address1);
        AssertSlots(0, 0, 0);
        provider.Restore(snapshot);
        AssertSlots(7, 17, 13);
        provider.GetOriginal(second, out UInt256 original);
        Assert.That(original, Is.EqualTo((UInt256)17));
    }

    [Test]
    public void Read_after_snapshot_sees_the_appended_large_journal_entry([Values] bool rememberByRead)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        for (int i = 0; i < 128; i++) provider.Set(new StorageCell(ctx.Address2, (UInt256)(uint)i), 1);
        StorageCell cell = new(ctx.Address1, 5);
        provider.Set(cell, 7);
        if (rememberByRead) provider.Get(cell, out _);
        else provider.Set(cell, 8);

        provider.TakeSnapshot();
        provider.Set(cell, 9);
        Assert.That(ReadSlot(provider, cell), Is.EqualTo((UInt256)9));
    }

    [Test]
    public void Reused_journal_positions_preserve_parent_and_transaction_values([Values(0, 128)] int parentSlots, [Values(0, 128)] int childSlots)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 0);
        StorageCell colliding = new(ctx.Address1, 16);
        StorageCell other = new(ctx.Address2, 0);
        for (int i = 0; i < parentSlots; i++) provider.Set(new StorageCell(ctx.Address2, (UInt256)(i + 32)), 41);
        provider.Get(first, out _);
        provider.Set(first, 5);
        Snapshot parent = provider.TakeSnapshot(newTransactionStart: true);
        provider.Set(first, 7);
        provider.Set(colliding, 11);
        for (int i = 0; i < childSlots; i++) provider.Set(new StorageCell(ctx.Address1, (UInt256)(i + 32)), 31);
        provider.Set(first, 13);
        provider.GetOriginal(first, out UInt256 original);
        Assert.That(original, Is.EqualTo((UInt256)5));
        provider.Restore(parent);
        provider.Set(other, 17);
        provider.Set(colliding, 19);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, first), Is.EqualTo((UInt256)5));
            Assert.That(ReadSlot(provider, colliding), Is.EqualTo((UInt256)19));
            Assert.That(ReadSlot(provider, other), Is.EqualTo((UInt256)17));
        }
        provider.Set(first, 23);
        provider.Restore(parent);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadSlot(provider, first), Is.EqualTo((UInt256)5));
            Assert.That(ReadSlot(provider, colliding), Is.EqualTo(UInt256.Zero));
            Assert.That(ReadSlot(provider, other), Is.EqualTo(UInt256.Zero));
        }
    }

    private static (bool, UInt256) BeforeClear(WorldState provider, in StorageCell cell)
    {
        bool cleared = provider.TryGetStorageBeforeClear(in cell, out UInt256 value);
        return (cleared, value);
    }

    [Test]
    public void Original_value_after_transaction_snapshots_unwind_is_the_block_original()
    {
        // 1. Block original 1 is committed.
        // 2. tx0 writes 2 without a transaction snapshot, tx1 stacks on it and writes 3: its original is 2.
        // 3. Reverting to before tx0 drops every transaction snapshot; a new write must meter against 1.
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        provider.Set(cell, (UInt256)1);
        provider.Commit(Frontier.Instance);

        provider.TakeSnapshot(newTransactionStart: true);
        provider.Get(cell, out _);
        provider.Set(cell, (UInt256)2);
        provider.TakeSnapshot(newTransactionStart: true);
        provider.GetOriginal(in cell, out UInt256 stackedOriginal);
        Assert.That(stackedOriginal, Is.EqualTo((UInt256)2), "a stacked transaction starts from the value tx0 left");
        provider.Set(cell, (UInt256)3);
        provider.GetOriginal(in cell, out stackedOriginal);
        Assert.That(stackedOriginal, Is.EqualTo((UInt256)2), "a same-transaction write keeps the transaction original");

        provider.Restore(Snapshot.EmptyPosition, Snapshot.EmptyPosition, Snapshot.EmptyPosition);
        provider.Get(cell, out UInt256 afterRevert);
        Assert.That(afterRevert, Is.EqualTo((UInt256)1), "precondition: both writes are reverted");
        provider.Set(cell, (UInt256)4);
        provider.Set(cell, (UInt256)5);
        provider.GetOriginal(in cell, out UInt256 blockOriginal);
        Assert.That(blockOriginal, Is.EqualTo((UInt256)1), "without transaction snapshots the original is the block original");
    }

    [Test]
    public void Original_value_requires_capture_even_when_a_write_head_exists([Values] bool writeFirst, [Values(0ul, 1ul, ulong.MaxValue)] ulong index)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, index);
        StorageCell other = new(ctx.Address1, index ^ 1);
        provider.Get(in other, out _);
        if (writeFirst) provider.Set(in cell, UInt256.One);

        Assert.Throws<InvalidOperationException>(() => provider.GetOriginal(in cell, out _));
    }

    [Test]
    public void Original_value_cache_ends_with_the_capture_round([Values] bool write, [Values] bool reset, [Values(2UL, (ulong)uint.MaxValue << 1)] ulong round)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        typeof(PersistentStorageProvider).GetField("_originalsRound", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(provider._persistentStorageProvider, round);
        StorageCell cell = new(ctx.Address1, 1);
        provider.Get(in cell, out _);
        provider.GetOriginal(in cell, out UInt256 original);
        Assert.That(original, Is.EqualTo(UInt256.Zero));
        if (write) provider.Set(in cell, UInt256.One);

        if (reset) provider.Reset(resetBlockChanges: false);
        else provider.Commit(Frontier.Instance);

        Assert.Throws<InvalidOperationException>(() => provider.GetOriginal(in cell, out _));
        provider.Get(in cell, out _);
        provider.GetOriginal(in cell, out original);
        Assert.That(original, Is.EqualTo(write && !reset ? UInt256.One : UInt256.Zero));
    }

    [Test]
    public void Same_address_different_index([Range(-1, 2)] int snapshot)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 2), new UInt256(_values[2], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 3), new UInt256(_values[3], isBigEndian: true));
        provider.Restore(Snapshot.EmptyPosition, snapshot, Snapshot.EmptyPosition);

        provider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue4);
        Assert.That(storageValue4, Is.EqualTo(new UInt256(_values[Math.Min(snapshot + 1, 1)], isBigEndian: true)));
    }

    [Test]
    public void Commit_restore()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 2), new UInt256(_values[2], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 3), new UInt256(_values[3], isBigEndian: true));
        provider.Commit(Frontier.Instance);
        provider.Set(new StorageCell(ctx.Address2, 1), new UInt256(_values[4], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address2, 2), new UInt256(_values[5], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address2, 3), new UInt256(_values[6], isBigEndian: true));
        provider.Commit(Frontier.Instance);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[7], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 2), new UInt256(_values[8], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 3), new UInt256(_values[9], isBigEndian: true));
        provider.Commit(Frontier.Instance);
        provider.Set(new StorageCell(ctx.Address2, 1), new UInt256(_values[10], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address2, 2), new UInt256(_values[11], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address2, 3), new UInt256(_values[12], isBigEndian: true));
        provider.Commit(Frontier.Instance);
        provider.Restore(Snapshot.Empty);

        provider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue5);
        Assert.That(storageValue5, Is.EqualTo(new UInt256(_values[7], isBigEndian: true)));
        provider.Get(new StorageCell(ctx.Address1, 2), out UInt256 storageValue6);
        Assert.That(storageValue6, Is.EqualTo(new UInt256(_values[8], isBigEndian: true)));
        provider.Get(new StorageCell(ctx.Address1, 3), out UInt256 storageValue7);
        Assert.That(storageValue7, Is.EqualTo(new UInt256(_values[9], isBigEndian: true)));
        provider.Get(new StorageCell(ctx.Address2, 1), out UInt256 storageValue8);
        Assert.That(storageValue8, Is.EqualTo(new UInt256(_values[10], isBigEndian: true)));
        provider.Get(new StorageCell(ctx.Address2, 2), out UInt256 storageValue9);
        Assert.That(storageValue9, Is.EqualTo(new UInt256(_values[11], isBigEndian: true)));
        provider.Get(new StorageCell(ctx.Address2, 3), out UInt256 storageValue10);
        Assert.That(storageValue10, Is.EqualTo(new UInt256(_values[12], isBigEndian: true)));
    }

    [Test]
    public void Commit_no_changes()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 2), new UInt256(_values[2], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 3), new UInt256(_values[3], isBigEndian: true));
        provider.Restore(Snapshot.Empty);
        provider.Commit(Frontier.Instance);

        provider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue11);
        Assert.That(storageValue11.IsZero, Is.True);
    }

    [Test]
    public void Commit_no_changes_2()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        Snapshot initial = provider.TakeSnapshot();
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        Snapshot first = provider.TakeSnapshot();
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
        Snapshot second = provider.TakeSnapshot();
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[3], isBigEndian: true));
        Snapshot third = provider.TakeSnapshot();
        provider.Restore(third);
        provider.Restore(second);
        provider.Restore(first);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[3], isBigEndian: true));
        provider.Restore(initial);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Get(new StorageCell(ctx.Address1, 1), out _);
        provider.Commit(Frontier.Instance);

        provider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue12);
        Assert.That(storageValue12.IsZero, Is.True);
    }

    [Test]
    public void Commit_trees_clear_caches_get_previous_root()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        // block 1
        Hash256 stateRoot;
        WorldState storageProvider = BuildStorageProvider(ctx);
        using (IDisposable _ = storageProvider.BeginScope(IWorldState.PreGenesis))
        {
            storageProvider.CreateAccount(ctx.Address1, 0);
            storageProvider.CreateAccount(ctx.Address2, 0);
            storageProvider.Commit(Frontier.Instance);
            storageProvider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
            storageProvider.Commit(Frontier.Instance);
            storageProvider.Commit(Frontier.Instance);
            storageProvider.CommitTree(0);
            stateRoot = ctx.StateProvider.StateRoot;
        }
        BlockHeader newBase = Build.A.BlockHeader.WithStateRoot(stateRoot).TestObject;

        // block 2
        using (IDisposable _ = storageProvider.BeginScope(newBase))
        {
            storageProvider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
            storageProvider.Commit(Frontier.Instance);
            storageProvider.CommitTree(0);
        }

        using (IDisposable _ = storageProvider.BeginScope(newBase))
        {
            Assert.That(storageProvider.AccountExists(ctx.Address1), Is.True);

            storageProvider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue51);
            byte[] valueAfter = storageValue51.ToMinimalBigEndian();

            Assert.That(valueAfter, Is.EqualTo(_values[1]));
        }
    }

    [Test]
    public void Storage_root_collect_recomputes_all_changed_contracts_amid_warm_reads()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);

        Address[] written =
        [
            new(Keccak.Compute("w1")),
            new(Keccak.Compute("w2")),
            new(Keccak.Compute("w3")),
            new(Keccak.Compute("w4")),
        ];

        Hash256 stateRoot;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            foreach (Address address in written)
            {
                provider.CreateAccount(address, 1);
            }
            provider.Commit(Frontier.Instance);

            for (int i = 0; i < written.Length; i++)
            {
                provider.Set(new StorageCell(written[i], 1), new UInt256(_values[i + 1], isBigEndian: true));
            }

            for (int i = 0; i < 64; i++)
            {
                provider.Get(new StorageCell(new Address(Keccak.Compute($"r{i}")), 1), out _);
            }

            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            stateRoot = provider.StateRoot;
        }

        BlockHeader head = Build.A.BlockHeader.WithStateRoot(stateRoot).TestObject;
        using (provider.BeginScope(head))
        {
            for (int i = 0; i < written.Length; i++)
            {
                provider.Get(new StorageCell(written[i], 1), out UInt256 storedValue);
                Assert.That(storedValue, Is.EqualTo(new UInt256(_values[i + 1], isBigEndian: true)),
                    $"storage for written contract {i} was not persisted");
            }
        }
    }

    [Test]
    public void Can_commit_when_exactly_at_capacity_regression()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        // block 1
        WorldState storageProvider = BuildStorageProvider(ctx);
        for (int i = 0; i < Resettable.StartCapacity; i++)
        {
            storageProvider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[i % 2], isBigEndian: true));
        }

        storageProvider.Commit(Frontier.Instance);
        ctx.StateProvider.Commit(Frontier.Instance);

        storageProvider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue52);
        byte[] valueAfter = storageValue52.ToMinimalBigEndian();
        Assert.That(valueAfter, Is.EqualTo(_values[(Resettable.StartCapacity + 1) % 2]));
    }

    /// <summary>
    /// Transient storage should be zero if uninitialized
    /// </summary>
    [Test]
    public void Can_tload_uninitialized_locations()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        // Should be 0 if not set
        provider.GetTransientState(new StorageCell(ctx.Address1, 1), out UInt256 storageValue13);
        Assert.That(storageValue13.IsZero, Is.True);

        // Should be 0 if loading from the same contract but different index
        provider.SetTransientState(new StorageCell(ctx.Address1, 2), new UInt256(_values[1], isBigEndian: true));
        provider.GetTransientState(new StorageCell(ctx.Address1, 1), out UInt256 storageValue14);
        Assert.That(storageValue14.IsZero, Is.True);

        // Should be 0 if loading from the same index but different contract
        provider.GetTransientState(new StorageCell(ctx.Address2, 1), out UInt256 storageValue15);
        Assert.That(storageValue15.IsZero, Is.True);
    }

    /// <summary>
    /// Simple transient storage test
    /// </summary>
    [Test]
    public void Can_tload_after_tstore()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);

        provider.SetTransientState(new StorageCell(ctx.Address1, 2), new UInt256(_values[1], isBigEndian: true));
        provider.GetTransientState(new StorageCell(ctx.Address1, 2), out UInt256 storageValue16);
        Assert.That(storageValue16, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));
    }

    /// <summary>
    /// Transient storage can be updated and restored
    /// </summary>
    /// <param name="snapshot">Snapshot to restore to</param>
    [Test]
    public void Tload_same_address_same_index_different_values_restore([Range(-1, 2)] int snapshot)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        Snapshot[] snapshots = new Snapshot[4];
        snapshots[0] = provider.TakeSnapshot();
        provider.SetTransientState(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        snapshots[1] = provider.TakeSnapshot();
        provider.SetTransientState(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
        snapshots[2] = provider.TakeSnapshot();
        provider.SetTransientState(new StorageCell(ctx.Address1, 1), new UInt256(_values[3], isBigEndian: true));
        snapshots[3] = provider.TakeSnapshot();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot, Is.EqualTo(snapshots[snapshot + 1].StorageSnapshot.TransientStorageSnapshot));
            // Persistent storage is unimpacted by transient storage
            Assert.That(snapshots[snapshot + 1].StorageSnapshot.PersistentStorageSnapshot, Is.EqualTo(-1));
        }

        provider.Restore(snapshots[snapshot + 1]);

        provider.GetTransientState(new StorageCell(ctx.Address1, 1), out UInt256 storageValue17);
        Assert.That(storageValue17, Is.EqualTo(new UInt256(_values[snapshot + 1], isBigEndian: true)));
    }

    /// <summary>A write of zero stores nothing, and that removal must still be revertible.</summary>
    /// <remarks>The shortcut is the set-then-clear shape a reentrancy guard produces. Deleting its journal
    /// entry leaves the cell reading zero after the revert — the guard would stay disarmed.</remarks>
    [Test]
    public void Transient_zero_write_is_revertible()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        provider.SetTransientState(cell, (UInt256)1);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.SetTransientState(cell, UInt256.Zero);
        provider.GetTransientState(cell, out UInt256 zeroed);
        Assert.That(zeroed, Is.EqualTo(UInt256.Zero), "precondition: the zero write took effect");

        provider.Restore(snapshot);

        provider.GetTransientState(cell, out UInt256 restored);
        Assert.That(restored, Is.EqualTo((UInt256)1));
    }

    /// <summary>A zero write to an absent cell journals nothing and must not cost a later revert.</summary>
    [Test]
    public void Transient_zero_write_to_absent_cell_journals_nothing()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell written = new(ctx.Address1, 1);
        StorageCell absent = new(ctx.Address1, 2);

        provider.SetTransientState(written, (UInt256)1);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.SetTransientState(absent, UInt256.Zero);
        Assert.That(provider.TakeSnapshot(), Is.EqualTo(snapshot), "a zero write to an absent cell adds no journal entry");

        provider.SetTransientState(written, (UInt256)2);
        provider.Restore(snapshot);

        using (Assert.EnterMultipleScope())
        {
            provider.GetTransientState(written, out UInt256 restored);
            Assert.That(restored, Is.EqualTo((UInt256)1), "the later write is reverted");
            provider.GetTransientState(absent, out UInt256 zero);
            Assert.That(zero, Is.EqualTo(UInt256.Zero), "the absent cell still reads zero");
        }
    }

    /// <summary>A rewrite of the value already there journals nothing, and must not cost a later revert.</summary>
    /// <remarks>The snapshot below is taken after the deduped write, so it names the same journal position as
    /// the one before it — an off-by-one in the shortcut would restore to the wrong side of the first write.</remarks>
    [Test]
    public void Transient_unchanged_write_does_not_break_a_later_revert()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        provider.SetTransientState(cell, (UInt256)1);
        provider.SetTransientState(cell, (UInt256)1);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.SetTransientState(cell, (UInt256)2);

        provider.Restore(snapshot);

        provider.GetTransientState(cell, out UInt256 value);
        Assert.That(value, Is.EqualTo((UInt256)1));
    }

    /// <summary>Zeroing an address's transient cells must be revertible, like any other write.</summary>
    [Test]
    public void Transient_clear_storage_is_revertible()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 1);
        StorageCell second = new(ctx.Address1, 2);
        StorageCell untouched = new(ctx.Address2, 1);

        provider.SetTransientState(first, (UInt256)1);
        provider.SetTransientState(second, (UInt256)2);
        provider.SetTransientState(untouched, (UInt256)3);
        Snapshot snapshot = provider.TakeSnapshot();

        provider.ClearStorage(ctx.Address1);

        using (Assert.EnterMultipleScope())
        {
            provider.GetTransientState(first, out UInt256 clearedFirst);
            Assert.That(clearedFirst, Is.EqualTo(UInt256.Zero));
            provider.GetTransientState(second, out UInt256 clearedSecond);
            Assert.That(clearedSecond, Is.EqualTo(UInt256.Zero));
            provider.GetTransientState(untouched, out UInt256 otherAddress);
            Assert.That(otherAddress, Is.EqualTo((UInt256)3), "another address is untouched");
        }

        provider.Restore(snapshot);

        using (Assert.EnterMultipleScope())
        {
            provider.GetTransientState(first, out UInt256 restoredFirst);
            Assert.That(restoredFirst, Is.EqualTo((UInt256)1));
            provider.GetTransientState(second, out UInt256 restoredSecond);
            Assert.That(restoredSecond, Is.EqualTo((UInt256)2));
        }
    }

    /// <summary>Nested reverts over the two shortcuts must unwind in order, innermost first.</summary>
    /// <remarks>The inner frame rewrites the value it was handed and then zeroes it; the outer one writes
    /// a fresh value. Restoring each in turn walks the journal across both shortcuts in one sequence.</remarks>
    [Test]
    public void Transient_nested_restores_unwind_in_order()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        provider.SetTransientState(cell, (UInt256)1);
        Snapshot outer = provider.TakeSnapshot();

        provider.SetTransientState(cell, (UInt256)2);
        Snapshot inner = provider.TakeSnapshot();

        provider.SetTransientState(cell, (UInt256)2);
        provider.SetTransientState(cell, UInt256.Zero);
        provider.GetTransientState(cell, out UInt256 zeroed);
        Assert.That(zeroed, Is.EqualTo(UInt256.Zero));

        provider.Restore(inner);
        provider.GetTransientState(cell, out UInt256 innerValue);
        Assert.That(innerValue, Is.EqualTo((UInt256)2), "the inner frame reverted");

        provider.Restore(outer);
        provider.GetTransientState(cell, out UInt256 outerValue);
        Assert.That(outerValue, Is.EqualTo((UInt256)1), "the outer frame reverted");
    }

    /// <summary>A transient write must not allocate: TSTORE is priced per call and can fill a block.</summary>
    /// <remarks>
    /// Reports the cheapest of several identical measurement windows. Allocation by the writes is bounded
    /// below by zero and every other allocation the runtime charges to this thread only adds to a window,
    /// so a per-write cost survives the minimum while a one-off chunk landing in one window does not.
    /// The warm-up runs first so no window pays a first-call cost.
    /// </remarks>
    [Test]
    [NonParallelizable]
    public void Transient_write_does_not_allocate()
    {
        const int Iterations = 1000;
        const int Windows = 5;

        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 2);

        Write(provider, in cell, Iterations);

        long allocated = long.MaxValue;
        for (int window = 0; window < Windows; window++)
        {
            provider.Reset();
            long start = GC.GetAllocatedBytesForCurrentThread();
            Write(provider, in cell, Iterations);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - start);
        }

        Assert.That(allocated, Is.Zero);

        // Alternate two words so no write takes the unchanged-value shortcut.
        static void Write(WorldState provider, in StorageCell cell, int iterations)
        {
            for (int i = 0; i < iterations; i++)
            {
                provider.SetTransientState(in cell, (i & 1) == 0 ? (UInt256)7 : (UInt256)9);
            }
        }
    }

    /// <summary>
    /// World states whose scopes overlap, as the prewarmer's do, must not each allocate the list that captures the
    /// originals of the slots they load: it is kept with the world state rather than handed back at every scope end.
    /// </summary>
    /// <remarks>
    /// More scopes than the shared pool can serve at once, which tries two larger sizes before allocating. Reports the
    /// cheapest of several rounds, as <see cref="Transient_write_does_not_allocate"/> does.
    /// </remarks>
    [Test]
    [NonParallelizable]
    public void Overlapping_scopes_reuse_their_original_value_lists()
    {
        const int Scopes = 4;
        const int Rounds = 5;

        StorageCell cell = new(TestItem.AddressA, 1);
        Context[] contexts = new Context[Scopes];
        BlockHeader[] bases = new BlockHeader[Scopes];
        IDisposable[] scopes = new IDisposable[Scopes];
        try
        {
            for (int i = 0; i < Scopes; i++)
            {
                contexts[i] = new Context(useFlat, setInitialState: false);
                bases[i] = WriteSlot(contexts[i].StateProvider, in cell);
            }

            ReadOverlapping();
            long allocated = long.MaxValue;
            for (int round = 0; round < Rounds; round++)
            {
                allocated = Math.Min(allocated, ReadOverlapping());
            }

            Assert.That(allocated, Is.LessThan(PersistentStorageProvider.PooledDictionaryCapacity * 16));
        }
        finally
        {
            foreach (Context context in contexts) context?.Dispose();
        }

        long ReadOverlapping()
        {
            for (int i = 0; i < Scopes; i++) scopes[i] = contexts[i].StateProvider.BeginScope(bases[i]);
            try
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < Scopes; i++) contexts[i].StateProvider.Get(in cell, out _);
                return GC.GetAllocatedBytesForCurrentThread() - start;
            }
            finally
            {
                for (int i = 0; i < Scopes; i++) scopes[i].Dispose();
            }
        }

        static BlockHeader WriteSlot(WorldState provider, in StorageCell cell)
        {
            using (provider.BeginScope(IWorldState.PreGenesis))
            {
                provider.CreateAccount(cell.Address, 1);
                provider.Set(in cell, (UInt256)7);
                provider.Commit(Frontier.Instance);
                provider.CommitTree(0);
                return Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
            }
        }
    }

    /// <summary>
    /// Commit will reset transient state
    /// </summary>
    [Test]
    public void Commit_resets_transient_state()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);

        provider.SetTransientState(new StorageCell(ctx.Address1, 2), new UInt256(_values[1], isBigEndian: true));
        provider.GetTransientState(new StorageCell(ctx.Address1, 2), out UInt256 storageValue18);
        Assert.That(storageValue18, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));

        provider.Commit(Frontier.Instance);
        provider.GetTransientState(new StorageCell(ctx.Address1, 2), out UInt256 storageValue19);
        Assert.That(storageValue19.IsZero, Is.True);
    }

    private static readonly UInt256[] StorageWords = [UInt256.Zero, UInt256.One, UInt256.MaxValue, new(0x0123456789abcdef, 0xfedcba9876543210, 0x1020304050607080, 0x8070605040302010)];

    [Test]
    public void Transient_writes_copy_values_and_skip_unchanged_values([ValueSource(nameof(StorageWords))] UInt256 value, [Values] bool traced)
    {
        using Context ctx = new(useFlat);
        IWorldState provider = BuildStorageProvider(ctx);
        if (traced)
        {
            TracedAccessWorldState decorator = new(provider, parallel: false);
            decorator.SetGeneratingBlockAccessList(new());
            provider = decorator;
        }
        StorageCell cell = new(ctx.Address1, 1);
        UInt256 expected = value;
        provider.SetTransientState(cell, in value);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.SetTransientState(cell, in value);
        Assert.That(provider.TakeSnapshot(), Is.EqualTo(snapshot));
        value ^= UInt256.One;
        provider.GetTransientState(cell, out UInt256 storageValue20);
        Assert.That(storageValue20, Is.EqualTo(expected));
        provider.Restore(Snapshot.Empty);
        provider.GetTransientState(cell, out UInt256 storageValue21);
        Assert.That(storageValue21.IsZero, Is.True);
    }

    [Test]
    public void Transient_clear_is_revertible([Values] bool destroy, [Values(0UL, 7UL)] ulong initialValue)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        StorageCell otherCell = new(ctx.Address2, 1);
        provider.SetTransientState(in cell, UInt256.One);
        provider.SetTransientState(in cell, (UInt256)initialValue);
        provider.SetTransientState(in otherCell, (UInt256)9);
        Snapshot snapshot = provider.TakeSnapshot();

        if (destroy) provider.MarkStorageDestroyed(ctx.Address1);
        else provider.ClearStorage(ctx.Address1);

        provider.GetTransientState(in cell, out UInt256 cleared);
        provider.GetTransientState(in otherCell, out UInt256 other);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cleared, Is.EqualTo(UInt256.Zero));
            Assert.That(other, Is.EqualTo((UInt256)9));
            Assert.That(provider.TakeSnapshot().StorageSnapshot.TransientStorageSnapshot,
                Is.EqualTo(snapshot.StorageSnapshot.TransientStorageSnapshot + (initialValue == 0 ? 0 : 1)));
        }

        provider.Restore(snapshot);
        provider.GetTransientState(in cell, out UInt256 restored);
        Assert.That(restored, Is.EqualTo((UInt256)initialValue));
    }

    [Test]
    public void Transient_write_invokes_decorator_override()
    {
        using Context ctx = new(useFlat);
        CountingWorldStateDecorator decorator = new(BuildStorageProvider(ctx));
        IWorldState provider = decorator;
        StorageCell cell = new(ctx.Address1, 1);
        provider.SetTransientState(cell, UInt256.One);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decorator.TransientWrites, Is.EqualTo(1));
            provider.GetTransientState(cell, out UInt256 storageValue22);
            Assert.That(storageValue22, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));
        }
    }

    [Test]
    public void Writes_coalesce_between_snapshots([Values] bool revertChild, [Values] bool transient)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);
        void Set(byte[] value)
        {
            if (transient) provider.SetTransientState(cell, new UInt256(value, isBigEndian: true));
            else provider.Set(cell, new UInt256(value, isBigEndian: true));
        }
        byte[] Get()
        {
            UInt256 value;
            if (transient) provider.GetTransientState(in cell, out value);
            else provider.Get(in cell, out value);
            return value.ToMinimalBigEndian();
        }
        int Position(Snapshot snapshot) => transient ? snapshot.StorageSnapshot.TransientStorageSnapshot : snapshot.StorageSnapshot.PersistentStorageSnapshot;
        Snapshot initial = provider.TakeSnapshot();
        for (int i = 1; i <= 4; i++) Set(_values[i]);
        Snapshot parent = provider.TakeSnapshot();
        Assert.That(Position(parent), Is.EqualTo(Position(initial) + 1));

        for (int i = 5; i <= 8; i++) Set(_values[i]);
        Snapshot child = provider.TakeSnapshot();
        Assert.That(Position(child), Is.EqualTo(Position(parent) + 1));
        if (revertChild)
        {
            provider.Restore(parent);
            Assert.That(Get(), Is.EqualTo(_values[4]));
        }

        for (int i = 9; i <= 12; i++) Set(_values[i]);
        Assert.That(Get(), Is.EqualTo(_values[12]));
        provider.Restore(parent);
        Assert.That(Get(), Is.EqualTo(_values[4]));
        provider.Restore(initial);
        Assert.That(Get().IsZero(), Is.True);
    }

    [Test]
    public void Journal_matches_snapshot_model([Values] bool transient)
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell[] cells = [new(ctx.Address1, 1), new(ctx.Address1, 2), new(ctx.Address2, 1)];
        UInt256[] values = new UInt256[cells.Length];
        List<(Snapshot Snapshot, UInt256[] Values)> snapshots = [(provider.TakeSnapshot(), (UInt256[])values.Clone())];
        Random random = new(1153);
        for (int step = 0; step < 2048; step++)
        {
            switch (random.Next(5))
            {
                case 0:
                    snapshots.Add((provider.TakeSnapshot(), (UInt256[])values.Clone()));
                    break;
                case 1:
                    int index = random.Next(snapshots.Count);
                    provider.Restore(snapshots[index].Snapshot);
                    values = (UInt256[])snapshots[index].Values.Clone();
                    snapshots.RemoveRange(index + 1, snapshots.Count - index - 1);
                    break;
                default:
                    int slot = random.Next(cells.Length);
                    values[slot] = StorageWords[random.Next(StorageWords.Length)];
                    if (transient) provider.SetTransientState(cells[slot], in values[slot]);
                    else provider.Set(cells[slot], in values[slot]);
                    break;
            }

            for (int slot = 0; slot < cells.Length; slot++)
            {
                UInt256 actual;
                if (transient) provider.GetTransientState(in cells[slot], out actual);
                else provider.Get(in cells[slot], out actual);
                Assert.That(actual, Is.EqualTo((UInt256)values[slot]), $"Step {step}, slot {slot}");
            }
        }
    }

    /// <summary>
    /// Reset will reset transient state
    /// </summary>
    [Test]
    public void Reset_resets_transient_state()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);

        provider.SetTransientState(new StorageCell(ctx.Address1, 2), new UInt256(_values[1], isBigEndian: true));
        provider.GetTransientState(new StorageCell(ctx.Address1, 2), out UInt256 storageValue23);
        Assert.That(storageValue23, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));

        provider.Reset();
        provider.GetTransientState(new StorageCell(ctx.Address1, 2), out UInt256 storageValue24);
        Assert.That(storageValue24.IsZero, Is.True);
    }

    /// <summary>
    /// Transient state does not impact persistent state
    /// </summary>
    /// <param name="snapshot">Snapshot to restore to</param>
    [Test]
    public void Transient_state_restores_independent_of_persistent_state([Range(-1, 2)] int snapshot)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        Snapshot[] snapshots = new Snapshot[4];

        // No updates
        snapshots[0] = provider.TakeSnapshot();

        // Only update transient
        provider.SetTransientState(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        snapshots[1] = provider.TakeSnapshot();

        // Update both
        provider.SetTransientState(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[9], isBigEndian: true));
        snapshots[2] = provider.TakeSnapshot();

        // Only update persistent
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[8], isBigEndian: true));
        snapshots[3] = provider.TakeSnapshot();

        provider.Restore(snapshots[snapshot + 1]);

        // Since we didn't update transient on the 3rd snapshot
        if (snapshot == 2)
        {
            snapshot--;
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshots[0].StorageSnapshot, Is.EqualTo(Snapshot.Storage.Empty));
            Assert.That(snapshots[1].StorageSnapshot, Is.EqualTo(new Snapshot.Storage(Snapshot.EmptyPosition, 0)));
            Assert.That(snapshots[2].StorageSnapshot, Is.EqualTo(new Snapshot.Storage(0, 1)));
            Assert.That(snapshots[3].StorageSnapshot, Is.EqualTo(new Snapshot.Storage(1, 1)));
        }

        provider.GetTransientState(new StorageCell(ctx.Address1, 1), out UInt256 storageValue25);
        Assert.That(storageValue25, Is.EqualTo(new UInt256(_values[snapshot + 1], isBigEndian: true)));
    }

    /// <summary>
    /// Persistent state does not impact transient state
    /// </summary>
    /// <param name="snapshot">Snapshot to restore to</param>
    [Test]
    public void Persistent_state_restores_independent_of_transient_state([Range(-1, 2)] int snapshot)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        Snapshot[] snapshots = new Snapshot[4];

        // No updates
        snapshots[0] = (provider).TakeSnapshot();

        // Only update persistent
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[1], isBigEndian: true));
        snapshots[1] = (provider).TakeSnapshot();

        // Update both
        provider.Set(new StorageCell(ctx.Address1, 1), new UInt256(_values[2], isBigEndian: true));
        provider.SetTransientState(new StorageCell(ctx.Address1, 1), new UInt256(_values[9], isBigEndian: true));
        snapshots[2] = (provider).TakeSnapshot();

        // Only update transient
        provider.SetTransientState(new StorageCell(ctx.Address1, 1), new UInt256(_values[8], isBigEndian: true));
        snapshots[3] = (provider).TakeSnapshot();

        provider.Restore(snapshots[snapshot + 1]);

        // Since we didn't update persistent on the 3rd snapshot
        if (snapshot == 2)
        {
            snapshot--;
        }

        Assert.That(snapshots, Is.EqualTo(new[] { Snapshot.Empty, new Snapshot(new Snapshot.Storage(0, Snapshot.EmptyPosition), Snapshot.EmptyPosition), new Snapshot(new Snapshot.Storage(1, 0), Snapshot.EmptyPosition), new Snapshot(new Snapshot.Storage(1, 1), Snapshot.EmptyPosition) }));

        provider.Get(new StorageCell(ctx.Address1, 1), out UInt256 storageValue26);
        Assert.That(storageValue26, Is.EqualTo(new UInt256(_values[snapshot + 1], isBigEndian: true)));
    }

    /// <summary>
    /// Reset will reset transient state
    /// </summary>
    [Test]
    public void Selfdestruct_clears_cache()
    {
        PreBlockCaches preBlockCaches = new(TestPreBlockCachesConfig.Small);
        using Context ctx = new(useFlat, preBlockCaches: preBlockCaches);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell accessedStorageCell = new(TestItem.AddressA, 1);
        StorageCell nonAccessedStorageCell = new(TestItem.AddressA, 2);
        preBlockCaches.StorageCache.Set(accessedStorageCell, new UInt256([1, 2, 3], isBigEndian: true));
        provider.Get(accessedStorageCell, out _);
        provider.Commit(Paris.Instance);
        provider.ClearStorage(TestItem.AddressA);
        provider.Get(accessedStorageCell, out UInt256 storageValue27);
        Assert.That(storageValue27, Is.EqualTo(UInt256.Zero));
        provider.Get(nonAccessedStorageCell, out UInt256 storageValue28);
        Assert.That(storageValue28, Is.EqualTo(UInt256.Zero));
    }

    /// <summary>The originals-probe memo must not answer across caching rounds.</summary>
    /// <remarks>tx1 memoizes (cell, v1) while writing v2; after commit the next transaction's original for
    /// the same cell is v2. A memo without the round in its key silently returns v1, which mis-meters every
    /// EIP-2200 SSTORE of tx2 without failing anything. Without root commits the cell stays in the block's
    /// changes, which still hold the pre-block value as <c>Before</c>.</remarks>
    [Test]
    public void Get_original_after_commit_is_the_new_rounds_original([Values] bool commitRoots)
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, (UInt256)1);

        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(ctx.Address1, 1);
            provider.Set(in cell, (UInt256)1);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            provider.Get(in cell, out _);
            provider.Set(in cell, (UInt256)2);
            provider.GetOriginal(in cell, out UInt256 firstTxOriginal);
            Assert.That(firstTxOriginal, Is.EqualTo((UInt256)1), "tx1 original is the committed value");

            provider.Commit(Frontier.Instance, commitRoots: commitRoots);

            provider.Get(in cell, out _);
            provider.GetOriginal(in cell, out UInt256 secondTxOriginal);
            Assert.That(secondTxOriginal, Is.EqualTo((UInt256)2), "tx2 original is tx1's write");
        }
    }

    // Rolling a storage clear back drops originals first captured under the clear, so anything caching a probe
    // of them has to let go: after the rollback the cell recaptures the block value, and only a stale cache can
    // still answer with the zero the clear planted.
    [Test]
    public void Rolling_back_a_storage_clear_forgets_originals_captured_under_the_clear()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(TestItem.AddressA, 1);

        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(TestItem.AddressA, 1);
            provider.Set(cell, (UInt256)1);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            Snapshot snapshot = provider.TakeSnapshot();
            provider.ClearStorage(TestItem.AddressA);

            provider.Get(cell, out _);
            provider.GetOriginal(cell, out UInt256 clearedOriginal);
            Assert.That(clearedOriginal, Is.EqualTo(UInt256.Zero),
                "precondition: the first capture happens under the clear");

            provider.Restore(snapshot);

            provider.Get(cell, out _);
            provider.GetOriginal(cell, out UInt256 restoredOriginal);
            Assert.That(restoredOriginal, Is.EqualTo((UInt256)1));
        }
    }

    // A batch that drops what it held stops accepting storage writes, so every clear the write-back issues has to be
    // re-checked. Each case leaves two clears to make, and pins that the second is never reached.
    [TestCase(StorageWriteStop.BeforeTheFirstClear, 0)]
    [TestCase(StorageWriteStop.AtARemovedAccountClear, 1)]
    [TestCase(StorageWriteStop.AtAContractClear, 1)]
    public void Detached_storage_changes_stop_at_the_clear_that_makes_the_batch_reject_storage_writes(
        StorageWriteStop stop, int expectedStorageBatches)
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            foreach (Address address in (Address[])[TestItem.AddressA, TestItem.AddressB, TestItem.AddressC])
            {
                provider.CreateAccount(address, 1);
                provider.Set(new StorageCell(address, 1), new UInt256(_values[1], isBigEndian: true));
            }

            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            if (stop == StorageWriteStop.AtARemovedAccountClear)
            {
                foreach (Address address in (Address[])[TestItem.AddressB, TestItem.AddressC])
                {
                    // Execution reads an account before removing it, and only a removal that saw storage on the
                    // account it read counts as taking that storage with it.
                    provider.GetNonce(address);
                    provider.DeleteAccount(address);
                }
            }
            else
            {
                provider.ClearStorage(TestItem.AddressA);
                provider.ClearStorage(TestItem.AddressB);
                // Would follow the clears, so it also pins that the slot writes are not reached.
                provider.Set(new StorageCell(TestItem.AddressA, 2), new UInt256(_values[2], isBigEndian: true));
            }

            provider.Commit(Frontier.Instance);
            using IWorldStateScopeProvider.IBlockChangeSnapshot snapshot = provider._persistentStorageProvider.DetachBlockChanges();

            IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch = Substitute.For<IWorldStateScopeProvider.IWorldStateWriteBatch>();
            bool accepts = stop != StorageWriteStop.BeforeTheFirstClear;
            RejectingStorageWriteBatch storageBatch = new(() => accepts = false);
            writeBatch.AcceptsStorageWrites.Returns(_ => accepts);
            writeBatch.CreateStorageWriteBatch(Arg.Any<Address>(), Arg.Any<int>()).Returns(storageBatch);

            snapshot.WriteTo(writeBatch);

            writeBatch.Received(expectedStorageBatches).CreateStorageWriteBatch(Arg.Any<Address>(), Arg.Any<int>());
            Assert.That(storageBatch.ClearCount, Is.EqualTo(expectedStorageBatches));
        }
    }

    private sealed class RejectingStorageWriteBatch(Action onClear) : IWorldStateScopeProvider.IStorageWriteBatch
    {
        public int ClearCount { get; private set; }
        public void Set(in UInt256 index, in UInt256 value) => Assert.Fail("Storage writes must stop after the batch rejects them.");
        public void Clear()
        {
            ClearCount++;
            onClear();
        }
        public void Dispose() { }
    }

    public enum StorageWriteStop
    {
        BeforeTheFirstClear,
        AtARemovedAccountClear,
        AtAContractClear,
    }

    [Test]
    public void Rolling_back_storage_clear_preserves_committed_storage(
        [Values] StorageClearRollback rollback, [Values] bool journaled)
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell previouslyRead = new(TestItem.AddressA, 1);
        StorageCell readAfterClear = new(TestItem.AddressA, 2);

        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(TestItem.AddressA, 100);
            provider.Set(previouslyRead, new UInt256(_values[7], isBigEndian: true));
            provider.Set(readAfterClear, new UInt256(_values[8], isBigEndian: true));
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            provider.Get(previouslyRead, out UInt256 storageValue29);
            Assert.That(storageValue29, Is.EqualTo(new UInt256(_values[7], isBigEndian: true)));
            if (journaled) provider.Set(in previouslyRead, in storageValue29);
            Snapshot snapshot = provider.TakeSnapshot();

            provider.ClearStorage(TestItem.AddressA);
            provider.Get(previouslyRead, out UInt256 storageValue30);
            Assert.That(storageValue30, Is.EqualTo(UInt256.Zero));
            provider.Get(readAfterClear, out UInt256 storageValue31);
            Assert.That(storageValue31, Is.EqualTo(UInt256.Zero));
            provider.GetOriginal(in readAfterClear, out UInt256 originalAfterClear);
            Assert.That(originalAfterClear, Is.EqualTo(UInt256.Zero));

            if (rollback == StorageClearRollback.ResetKeepingBlockChanges)
            {
                provider.Set(previouslyRead, new UInt256(_values[1], isBigEndian: true));
                provider.ClearStorage(TestItem.AddressA);
            }

            if (rollback == StorageClearRollback.Snapshot)
            {
                provider.Restore(snapshot);
            }
            else
            {
                provider.Reset(resetBlockChanges: false);
            }

            Assert.Throws<InvalidOperationException>(() => provider.GetOriginal(in readAfterClear, out _));

            using (Assert.EnterMultipleScope())
            {
                provider.Get(previouslyRead, out UInt256 storageValue32);
                Assert.That(storageValue32, Is.EqualTo(new UInt256(_values[7], isBigEndian: true)));
                provider.GetOriginal(in previouslyRead, out UInt256 previouslyReadOriginal);
                Assert.That(previouslyReadOriginal, Is.EqualTo(new UInt256(_values[7], isBigEndian: true)));
                provider.Get(readAfterClear, out UInt256 storageValue33);
                Assert.That(storageValue33, Is.EqualTo(new UInt256(_values[8], isBigEndian: true)));
                provider.GetOriginal(in readAfterClear, out UInt256 readAfterClearOriginal);
                Assert.That(readAfterClearOriginal, Is.EqualTo(new UInt256(_values[8], isBigEndian: true)));
            }

            provider.Commit(Frontier.Instance);
            provider.CommitTree(baseBlock.Number + 1);
            Assert.That(provider.StateRoot, Is.EqualTo(baseBlock.StateRoot));
        }
    }

    [Test]
    public void Clearing_storage_preserves_other_accounts_across_restore_and_commit(
        [Values] bool readBeforeClear, [Values] bool writeBeforeClear)
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell clearedCell = new(TestItem.AddressA, 1);
        StorageCell otherCell = new(TestItem.AddressB, 1);
        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(TestItem.AddressA, 1);
            provider.CreateAccount(TestItem.AddressB, 1);
            provider.Set(clearedCell, (UInt256)7);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            provider.Get(otherCell, out _);
            provider.Set(otherCell, (UInt256)9);
            if (readBeforeClear) provider.Get(clearedCell, out _);
            if (writeBeforeClear) provider.Set(clearedCell, (UInt256)8);
            Snapshot snapshot = provider.TakeSnapshot();

            provider.ClearStorage(TestItem.AddressA);
            AssertSlots(UInt256.Zero);
            AssertOtherOriginal();
            if (!readBeforeClear && !writeBeforeClear)
            {
                provider.GetOriginal(clearedCell, out UInt256 original);
                Assert.That(original, Is.EqualTo(UInt256.Zero));
            }

            provider.Restore(snapshot);
            AssertSlots(writeBeforeClear ? (UInt256)8 : (UInt256)7);
            AssertOtherOriginal();

            provider.ClearStorage(TestItem.AddressA);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(1);
            baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock)) AssertSlots(UInt256.Zero);

        void AssertOtherOriginal()
        {
            provider.GetOriginal(otherCell, out UInt256 original);
            Assert.That(original, Is.EqualTo(UInt256.Zero));
        }

        void AssertSlots(UInt256 expected)
        {
            provider.Get(clearedCell, out UInt256 clearedValue);
            provider.Get(otherCell, out UInt256 otherValue);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(clearedValue, Is.EqualTo(expected));
                Assert.That(otherValue, Is.EqualTo((UInt256)9));
            }
        }
    }

    [Test]
    public void Storage_map_release_rejects_pending_writes_and_ends_the_originals_round([Values] bool detach)
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(TestItem.AddressA, 1);
        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(TestItem.AddressA, 1);
            provider.Set(cell, (UInt256)42);
            Assert.That(DropMap, Throws.InvalidOperationException);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using IDisposable scope = provider.BeginScope(baseBlock);
        provider.Get(cell, out _);
        provider.GetOriginal(cell, out _);
        Assert.That(DropMap, Throws.Nothing);
        Assert.That(() => provider.GetOriginal(cell, out _), Throws.InvalidOperationException);
        provider.Get(cell, out UInt256 value);
        provider.GetOriginal(cell, out UInt256 original);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo((UInt256)42));
            Assert.That(original, Is.EqualTo(value));
        }

        void DropMap()
        {
            if (detach)
            {
                using IWorldStateScopeProvider.IBlockChangeSnapshot snapshot = provider._persistentStorageProvider.DetachBlockChanges();
            }
            else
            {
                provider._persistentStorageProvider.ClearStorageMap();
            }
        }
    }

    [Test]
    public void Clearing_unaccessed_empty_storage_is_a_noop([Values] bool accountExists)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        if (accountExists)
        {
            provider.CreateAccount(TestItem.AddressA, 1);
        }

        Snapshot before = provider.TakeSnapshot();
        provider.ClearStorage(TestItem.AddressA);
        Snapshot after = provider.TakeSnapshot();

        Assert.That(after.StorageSnapshot.PersistentStorageSnapshot,
            Is.EqualTo(before.StorageSnapshot.PersistentStorageSnapshot));
    }

    [Test]
    public void Restored_storage_clear_reuses_dictionary()
    {
        const int ReadCount = 64;

        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell existingCell = new(ctx.Address1, 1);

        provider.Set(existingCell, new UInt256(_values[1], isBigEndian: true));
        provider.Commit(Frontier.Instance);
        object blockChange = GetBlockChange(provider, ctx.Address1);
        Snapshot snapshot = provider.TakeSnapshot();

        provider.ClearStorage(ctx.Address1);
        for (int i = 0; i < ReadCount; i++)
        {
            provider.Get(new StorageCell(ctx.Address1, (UInt256)(i + 2)), out _);
        }

        object clearedDictionary = GetDictionary(blockChange);
        int clearedCapacity = GetCapacity(blockChange);

        provider.Restore(snapshot);
        provider.ClearStorage(ctx.Address1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(GetDictionary(blockChange), Is.SameAs(clearedDictionary));
            Assert.That(GetCapacity(blockChange), Is.EqualTo(clearedCapacity));
        }
    }

    /// <summary>A destroy must drop the read memo with no commit behind it to bump the round.</summary>
    /// <remarks>Every other destroy test commits between the destroy and the re-read, and that commit's
    /// round bump invalidates the memo on its own — so they all pass with the destroy's own invalidation
    /// deleted. This sequence is the one that does not.</remarks>
    [Test]
    public void Destroy_without_a_commit_is_not_answered_from_the_read_memo()
    {
        using Context ctx = new(useFlat);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        provider.Set(cell, (UInt256)1);
        provider.Commit(Frontier.Instance);

        provider.Get(cell, out UInt256 armingRead);
        Assert.That(armingRead, Is.EqualTo((UInt256)1), "precondition: the read arms the memo");

        provider.MarkStorageDestroyed(ctx.Address1);

        provider.Get(cell, out UInt256 afterDestroy);
        Assert.That(afterDestroy, Is.EqualTo(UInt256.Zero));
    }

    [Test]
    public void Destroy_only_round_does_not_leak_into_next_transaction()
    {
        // tx1 destroys a contract without touching any storage cell; tx2 (same block)
        // revives the address and writes — a leaked mark would drop tx2's write at commit.
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        provider.MarkStorageDestroyed(ctx.Address1);
        provider.Commit(Frontier.Instance);

        provider.Set(cell, new UInt256(_values[7], isBigEndian: true));
        provider.Commit(Frontier.Instance);

        provider.Get(cell, out UInt256 storageValue34);
        Assert.That(storageValue34, Is.EqualTo(new UInt256(_values[7], isBigEndian: true)), "revived contract's write must survive the previous round's destroy mark");
    }

    [Test]
    public void Destroy_of_committed_storage_reads_zero()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(TestItem.AddressA, 1);

        BlockHeader baseBlock = null;
        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.Set(cell, (UInt256)7);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            provider.Get(cell, out UInt256 storageValue35);
            Assert.That(storageValue35, Is.EqualTo((UInt256)7), "precondition: committed value visible");

            provider.MarkStorageDestroyed(TestItem.AddressA);
            provider.Commit(Frontier.Instance);

            provider.Get(cell, out UInt256 storageValue36);
            Assert.That(storageValue36, Is.EqualTo(UInt256.Zero), "committed prior-block storage must read zero after destroy");
        }
    }

    [Test]
    public void Same_block_revival_reads_zero_for_unrewritten_slots()
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell rewritten = new(ctx.Address1, 1);
        StorageCell untouched = new(ctx.Address1, 2);

        provider.Set(rewritten, new UInt256(_values[1], isBigEndian: true));
        provider.Set(untouched, new UInt256(_values[2], isBigEndian: true));
        provider.MarkStorageDestroyed(ctx.Address1);
        provider.Commit(Frontier.Instance);

        provider.Set(rewritten, new UInt256(_values[3], isBigEndian: true));
        provider.Commit(Frontier.Instance);

        provider.Get(rewritten, out UInt256 storageValue37);
        Assert.That(storageValue37, Is.EqualTo(new UInt256(_values[3], isBigEndian: true)), "revived contract's rewritten slot must hold the new value");
        provider.Get(untouched, out UInt256 storageValue38);
        Assert.That(storageValue38, Is.EqualTo(UInt256.Zero), "un-rewritten slot of a destroyed contract must read zero, not the pre-destroy write");
    }

    [Test]
    public void Destroyed_storage_propagates_to_database_across_blocks()
    {
        // Pre-6780 shape: contract with committed prior-block storage is destroyed via the
        // mark path; a later block must read zero FROM THE DATABASE (the in-block marker is gone).
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(TestItem.AddressA, 1);

        BlockHeader baseBlock = null;
        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.Set(cell, (UInt256)7);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            provider.MarkStorageDestroyed(TestItem.AddressA);
            provider.DeleteAccount(TestItem.AddressA);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(baseBlock.Number + 1);
            baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(provider.StateRoot).TestObject;
        }

        // Advance past the flat snapshot retention so the destroy-block diff is pruned
        // from memory and the final read can only be served by the persisted store.
        for (int i = 0; i < 4; i++)
        {
            using (provider.BeginScope(baseBlock))
            {
                provider.Commit(Frontier.Instance);
                provider.CommitTree(baseBlock.Number + 1);
                baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(provider.StateRoot).TestObject;
            }
        }

        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.Get(cell, out UInt256 storageValue39);
            Assert.That(storageValue39, Is.EqualTo(UInt256.Zero), "destroyed storage must be gone from the persisted store, not only from the in-block marker");
        }
    }

    [Test]
    public void Buildup_round_destroy_keeps_later_redeploy_writes()
    {
        // Block production spans the whole block in one round (no per-tx Commit), so the
        // journaled clear must be used there: a redeploy after the destroy writes on top of
        // the zeroing and must survive, while un-rewritten slots stay zero.
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell rewritten = new(ctx.Address1, 1);
        StorageCell untouched = new(ctx.Address1, 2);

        provider.Set(rewritten, new UInt256(_values[1], isBigEndian: true));
        provider.Set(untouched, new UInt256(_values[2], isBigEndian: true));
        provider.ClearStorage(ctx.Address1);
        provider.Set(rewritten, new UInt256(_values[3], isBigEndian: true));
        provider.Commit(Frontier.Instance);

        provider.Get(rewritten, out UInt256 storageValue40);
        Assert.That(storageValue40, Is.EqualTo(new UInt256(_values[3], isBigEndian: true)), "redeploy write after in-round destroy must survive the commit");
        provider.Get(untouched, out UInt256 storageValue41);
        Assert.That(storageValue41, Is.EqualTo(UInt256.Zero), "un-rewritten slot of the destroyed contract must stay zero");
    }

    [Test]
    public void Selfdestruct_works_across_blocks()
    {
        using Context ctx = new(useFlat, setInitialState: false, trackWrittenData: true);
        WorldState provider = BuildStorageProvider(ctx);

        BlockHeader baseBlock = null;
        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.Set(new StorageCell(TestItem.AddressA, 100), (UInt256)1);
            provider.Set(new StorageCell(TestItem.AddressA, 200), (UInt256)2);

            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);

            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        Hash256 originalStateRoot = baseBlock.StateRoot;

        ctx.WrittenData.Clear();

        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.ClearStorage(TestItem.AddressA);
            provider.Set(new StorageCell(TestItem.AddressA, 101), (UInt256)10);
            provider.Set(new StorageCell(TestItem.AddressA, 200), (UInt256)2);

            provider.Commit(Frontier.Instance);
            provider.CommitTree(baseBlock.Number + 1);

            baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(provider.StateRoot).TestObject;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseBlock.StateRoot, Is.Not.EqualTo(originalStateRoot));

            Assert.That(ctx.WrittenData.SelfDestructed[TestItem.AddressA], Is.True);
        }
        ctx.WrittenData.Clear();

        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.ClearStorage(TestItem.AddressA);
            provider.Set(new StorageCell(TestItem.AddressA, 100), (UInt256)1);
            provider.Set(new StorageCell(TestItem.AddressA, 200), (UInt256)2);

            provider.Commit(Frontier.Instance);
            provider.CommitTree(baseBlock.Number + 1);

            baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(provider.StateRoot).TestObject;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseBlock.StateRoot, Is.EqualTo(originalStateRoot));

            Assert.That(ctx.WrittenData.SelfDestructed[TestItem.AddressA], Is.True);
        }
    }

    [Test]
    public void Selfdestruct_works_even_when_its_the_only_call()
    {
        using Context ctx = new(useFlat, setInitialState: false, trackWrittenData: true);
        WorldState provider = BuildStorageProvider(ctx);

        BlockHeader baseBlock = null;
        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.Set(new StorageCell(TestItem.AddressA, 100), (UInt256)1);
            provider.Set(new StorageCell(TestItem.AddressA, 200), (UInt256)2);

            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);

            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        ctx.WrittenData.Clear();

        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.ClearStorage(TestItem.AddressA);
            provider.DeleteAccount(TestItem.AddressA);

            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);

            baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(provider.StateRoot).TestObject;
        }

        Assert.That(ctx.WrittenData.SelfDestructed[TestItem.AddressA], Is.True);
        ctx.WrittenData.Clear();

        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.Get(new StorageCell(TestItem.AddressA, 100), out UInt256 storageValue42);
            Assert.That(storageValue42, Is.EqualTo(UInt256.Zero));

            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
        }
    }

    [Test]
    public void Selfdestruct_in_the_same_transaction()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);

        BlockHeader baseBlock = null;
        using (provider.BeginScope(baseBlock))
        {
            provider.CreateAccountIfNotExists(TestItem.AddressA, 100);
            provider.Set(new StorageCell(TestItem.AddressA, 100), (UInt256)1);
            provider.Set(new StorageCell(TestItem.AddressA, 200), (UInt256)2);
            provider.ClearStorage(TestItem.AddressA);
            provider.DeleteAccount(TestItem.AddressA);

            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);

            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        Assert.That(baseBlock.StateRoot, Is.EqualTo(Keccak.EmptyTreeHash));
    }

    [Test]
    public void Selfdestruct_persist_between_commit()
    {
        PreBlockCaches preBlockCaches = new(TestPreBlockCachesConfig.Small);
        using Context ctx = new(useFlat, preBlockCaches: preBlockCaches);
        StorageCell accessedStorageCell = new(TestItem.AddressA, 1);
        preBlockCaches.StorageCache.Set(accessedStorageCell, new UInt256([1, 2, 3], isBigEndian: true));

        WorldState provider = BuildStorageProvider(ctx);
        provider.Get(accessedStorageCell, out UInt256 storageValue43);
        Assert.That(storageValue43, Is.EqualTo((UInt256)0x010203));
        provider.ClearStorage(TestItem.AddressA);
        provider.Commit(Paris.Instance);
        provider.Get(accessedStorageCell, out UInt256 storageValue44);
        Assert.That(storageValue44, Is.EqualTo(UInt256.Zero));
    }

    [Test]
    public void Commit_reports_latest_surviving_write_once([Values] bool clearStorage, [Values] bool restore)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 100);
        StorageCell second = new(ctx.Address1, 101);
        StorageCell untouched = new(ctx.Address1, 102);
        provider.Set(first, new UInt256(_values[1], isBigEndian: true));
        provider.Set(second, new UInt256(_values[2], isBigEndian: true));
        provider.Set(untouched, new UInt256(_values[3], isBigEndian: true));
        provider.Commit(Frontier.Instance);
        provider.Get(first, out _);
        provider.Get(second, out _);
        provider.Get(untouched, out _);
        provider.Set(first, new UInt256(_values[4], isBigEndian: true));
        provider.Set(second, new UInt256(_values[5], isBigEndian: true));
        Snapshot snapshot = provider.TakeSnapshot();
        if (clearStorage) provider.ClearStorage(ctx.Address1);
        provider.Set(first, new UInt256(_values[6], isBigEndian: true));
        provider.Set(second, new UInt256(_values[7], isBigEndian: true));
        provider.Set(first, new UInt256(_values[8], isBigEndian: true));
        if (restore) provider.Restore(snapshot);
        ReadCollectingStorageTracer tracer = new();

        provider.Commit(Frontier.Instance, tracer);

        byte[] firstValue = _values[restore ? 4 : 8];
        byte[] secondValue = _values[restore ? 5 : 7];
        using (Assert.EnterMultipleScope())
        {
            provider.Get(first, out UInt256 storageValue45);
            Assert.That(storageValue45, Is.EqualTo(new UInt256(firstValue, isBigEndian: true)));
            provider.Get(second, out UInt256 storageValue46);
            Assert.That(storageValue46, Is.EqualTo(new UInt256(secondValue, isBigEndian: true)));
            provider.Get(untouched, out UInt256 storageValue47);
            Assert.That(storageValue47, Is.EqualTo(new UInt256(_values[clearStorage && !restore ? 0 : 3], isBigEndian: true)));
            Assert.That(tracer.Changes, Has.Count.EqualTo(clearStorage && !restore ? 3 : 2));
            Assert.That(tracer.Changes[0].Cell, Is.EqualTo(first), "storage changes follow surviving-head insertion order");
            Assert.That(tracer.Changes[1].Cell, Is.EqualTo(second));
            Assert.That(tracer.Changes.FindAll(change => change.Cell.Equals(first)), Has.Count.EqualTo(1));
            Assert.That(tracer.Changes.Find(change => change.Cell.Equals(first)).Before, Is.EqualTo(_values[1]));
            Assert.That(tracer.Changes.Find(change => change.Cell.Equals(first)).After, Is.EqualTo(firstValue));
            Assert.That(tracer.Changes.Find(change => change.Cell.Equals(second)).Before, Is.EqualTo(_values[2]));
            Assert.That(tracer.Changes.Find(change => change.Cell.Equals(second)).After, Is.EqualTo(secondValue));
        }
    }

    [Test]
    public void Commit_ReadOnlyRound_ReportsStorageReadsToTracer([Values(1, 2048)] int slotCount)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell[] readCells = new StorageCell[slotCount];
        for (int i = 0; i < readCells.Length; i++)
        {
            readCells[i] = new StorageCell(TestItem.AddressA, (UInt256)(i + 1));
            provider.Get(readCells[i], out _);
        }
        provider.Get(readCells[0], out _);

        ReadCollectingStorageTracer tracer = new();
        provider.Commit(Frontier.Instance, tracer);

        Assert.That(tracer.Reads.OrderBy(cell => cell.Index), Is.EqualTo(readCells));

        // The round's read capture must be cleared by the read-only commit:
        // a subsequent commit without new reads reports nothing.
        ReadCollectingStorageTracer secondRoundTracer = new();
        provider.Commit(Frontier.Instance, secondRoundTracer);

        Assert.That(secondRoundTracer.Reads, Is.Empty);
    }

    [Test]
    public void GetOriginal_WriteAfterManyReads_PreservesOriginalValue([Values(2, 2048)] int slotCount)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 1);
        provider.Set(first, (UInt256)17);
        provider.Commit(Frontier.Instance);

        for (int i = 1; i <= slotCount; i++)
        {
            provider.Get(new StorageCell(ctx.Address1, (UInt256)i), out _);
        }

        provider.Set(first, (UInt256)23);
        provider.GetOriginal(first, out UInt256 original);
        provider.Get(first, out UInt256 current);
        provider.GetOriginal(first, out UInt256 repeatedOriginal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(original, Is.EqualTo((UInt256)17));
            Assert.That(current, Is.EqualTo((UInt256)23));
            Assert.That(repeatedOriginal, Is.EqualTo(original));
        }
    }

    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [TestCase(false, false, true)]
    public void GetOriginal_ClearAfterPendingReads_UsesTransactionStartValue(bool destroy, bool restore, bool nextTransaction)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 1);
        provider.Set(first, (UInt256)17);
        provider.Commit(Frontier.Instance);

        for (int i = 1; i <= 2048; i++)
        {
            provider.Get(new StorageCell(ctx.Address1, (UInt256)i), out _);
        }

        Snapshot snapshot = provider.TakeSnapshot();
        if (destroy) provider.MarkStorageDestroyed(ctx.Address1);
        else provider.ClearStorage(ctx.Address1);

        if (nextTransaction) provider.TakeSnapshot(newTransactionStart: true);
        provider.Get(first, out UInt256 cleared);
        provider.GetOriginal(first, out UInt256 original);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cleared, Is.EqualTo(UInt256.Zero));
            Assert.That(original, Is.EqualTo(nextTransaction ? UInt256.Zero : (UInt256)17));
        }

        if (restore)
        {
            provider.Restore(snapshot);
            provider.Get(first, out UInt256 restored);
            provider.GetOriginal(first, out UInt256 restoredOriginal);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(restored, Is.EqualTo((UInt256)17));
                Assert.That(restoredOriginal, Is.EqualTo((UInt256)17));
            }
        }
    }

    [Test]
    public void Commit_WhenEmptyStorageSlotIsWrittenBackToItsOriginal_LeavesTheStorageRootAlone()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(ctx.Address1, 1);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(baseBlock))
        {
            provider.Get(cell, out UInt256 original);
            provider.Set(cell, (UInt256)1);
            provider.Set(cell, UInt256.Zero);
            provider.Commit(Frontier.Instance, NullStateTracer.Instance, commitRoots: false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(original, Is.EqualTo(UInt256.Zero), "precondition: the contract's storage starts empty");
                Assert.That(((ICollection)GetPrivateField(provider._persistentStorageProvider, "_toUpdateRoots")).Count, Is.Zero,
                    "the first read of an empty-storage contract keeps its round stamp, so a slot written back to its original is not saved");
            }
        }
    }

    [TestCase(false, TestName = "Clear")]
    [TestCase(true, TestName = "Destroy")]
    public void GetOriginal_RereadUnderClearAfterMemoMoved_ReturnsPreClearValue(bool destroy)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell first = new(ctx.Address1, 1);
        StorageCell other = new(ctx.Address1, 2);
        provider.Set(first, (UInt256)17);
        provider.Commit(Frontier.Instance);

        provider.Get(first, out _);
        if (destroy) provider.MarkStorageDestroyed(ctx.Address1);
        else provider.ClearStorage(ctx.Address1);

        provider.Get(first, out UInt256 cleared);
        provider.Get(other, out _);
        provider.GetOriginal(first, out UInt256 original);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cleared, Is.EqualTo(UInt256.Zero), "the clear zeroes the slot for the rest of the round");
            Assert.That(original, Is.EqualTo((UInt256)17), "the original is the value before the clear, even after another read moved the memo");
        }
    }

    [TestCase(RoundBoundary.None)]
    [TestCase(RoundBoundary.ResetKeepingBlockChanges)]
    [TestCase(RoundBoundary.ReadOnlyCommit)]
    [TestCase(RoundBoundary.CommitAfterWrite)]
    public void Original_available_after_repeat_read(RoundBoundary boundary)
    {
        using Context ctx = new(useFlat, preBlockCaches: null);
        WorldState provider = BuildStorageProvider(ctx);
        StorageCell cell = new(ctx.Address1, 1);

        provider.Set(cell, new UInt256(_values[1], isBigEndian: true));
        provider.Commit(Frontier.Instance);

        provider.Get(cell, out _);

        switch (boundary)
        {
            case RoundBoundary.ResetKeepingBlockChanges:
                provider.Reset(resetBlockChanges: false);
                break;
            case RoundBoundary.ReadOnlyCommit:
                provider.Commit(Frontier.Instance);
                break;
            case RoundBoundary.CommitAfterWrite:
                // A write in the round is what routes the commit through CommitCore, the clear
                // site that a read-only commit skips.
                provider.Set(new StorageCell(ctx.Address1, 2), new UInt256(_values[2], isBigEndian: true));
                provider.Commit(Frontier.Instance);
                break;
        }

        provider.Get(cell, out _);

        provider.GetOriginal(in cell, out UInt256 originalValue);
        Assert.That(originalValue, Is.EqualTo(new UInt256(_values[1], isBigEndian: true)));
    }

    [Test]
    public void Eip161_pruned_storage_is_unreadable_after_storage_cache_clear()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        IWorldState worldState = ctx.StateProvider;
        StorageCell cell = new(TestItem.AddressA, 1);
        BlockHeader baseBlock;

        using (worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(TestItem.AddressA, 0);
            worldState.Set(cell, new UInt256((ReadOnlySpan<byte>)[1, 2, 3], isBigEndian: true));
            worldState.Commit(SpuriousDragon.Instance);
            worldState.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(worldState.StateRoot).WithNumber(0).TestObject;
        }

        using (worldState.BeginScope(baseBlock))
        {
            Assert.That(worldState.AccountExists(TestItem.AddressA), Is.False);

            Snapshot before = worldState.TakeSnapshot();
            worldState.ClearStorage(TestItem.AddressA);
            Snapshot after = worldState.TakeSnapshot();
            worldState.Get(cell, out UInt256 storageValue48);
            byte[] value = storageValue48.ToMinimalBigEndian();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(after.StorageSnapshot.PersistentStorageSnapshot,
                    Is.EqualTo(before.StorageSnapshot.PersistentStorageSnapshot));
                Assert.That(value, Is.EqualTo(StorageTree.ZeroBytes));
            }
        }
    }

    [Test]
    public void Clear_after_same_block_account_deletion_clears_backing_storage([Values] bool recreateAsBalanceOnly)
    {
        using Context ctx = new(useFlat, setInitialState: false);
        IWorldState worldState = ctx.StateProvider;
        StorageCell cell = new(TestItem.AddressA, 1);
        BlockHeader baseBlock;

        using (worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(TestItem.AddressA, 0);
            worldState.Set(cell, new UInt256((ReadOnlySpan<byte>)[1, 2, 3], isBigEndian: true));
            worldState.Commit(Frontier.Instance);
            worldState.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(worldState.StateRoot).WithNumber(0).TestObject;
        }

        using (worldState.BeginScope(baseBlock))
        {
            worldState.DeleteAccount(TestItem.AddressA);
            worldState.Commit(SpuriousDragon.Instance, commitRoots: false);

            if (recreateAsBalanceOnly)
            {
                worldState.CreateAccount(TestItem.AddressA, 1);
                worldState.Commit(SpuriousDragon.Instance, commitRoots: false);
            }

            worldState.ClearStorage(TestItem.AddressA);

            worldState.Get(cell, out UInt256 storageValue49);
            Assert.That(storageValue49, Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void StorageClearSelfDestruct()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        IWorldState worldState = ctx.StateProvider;

        Hash256 stateRoot = null;

        using (IDisposable _ = worldState.BeginScope(IWorldState.PreGenesis))
        {
            // Set something
            worldState.CreateAccount(TestItem.AddressA, 10);
            worldState.Set(new StorageCell(TestItem.AddressA, 1), new UInt256(Bytes.FromHexString("aaaa"), isBigEndian: true));
            worldState.Commit(SpuriousDragon.Instance);
            worldState.CommitTree(0);
            stateRoot = worldState.StateRoot;
        }

        using (IDisposable _ = worldState.BeginScope(Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(0).TestObject))
        {
            // Set storage to a different value
            worldState.Set(new StorageCell(TestItem.AddressA, 1), new UInt256(Bytes.FromHexString("bbbb"), isBigEndian: true));
            worldState.Commit(SpuriousDragon.Instance);

            // Delete but no clear storage
            worldState.DeleteAccount(TestItem.AddressA);
            worldState.Commit(SpuriousDragon.Instance);

            worldState.CommitTree(1);
            stateRoot = worldState.StateRoot;
        }

        using (IDisposable _ = worldState.BeginScope(Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(1).TestObject))
        {
            worldState.Get(new StorageCell(TestItem.AddressA, 1), out UInt256 storageValue50);
            Assert.That(storageValue50.IsZero, Is.True);
        }
    }

    [Test]
    public void Set_empty_value_for_storage_cell_without_read_clears_data(
        [Values(2, 1000)] int numItems, [Values] bool overwriteBeforeDelete)
    {
        using Context ctx = new(useFlat, setInitialState: false);
        IWorldState worldState = ctx.StateProvider;
        using IDisposable disposable = worldState.BeginScope(IWorldState.PreGenesis);
        worldState.CreateAccount(TestItem.AddressA, 1);
        worldState.Commit(Prague.Instance);
        worldState.CommitTree(0);
        Hash256 emptyHash = worldState.StateRoot;

        for (int i = 0; i < numItems; i++)
        {
            UInt256 asUInt256 = (UInt256)(i + 1);
            worldState.Set(new StorageCell(TestItem.AddressA, (UInt256)i), new UInt256(asUInt256.ToBigEndian(), isBigEndian: true));
        }
        worldState.Commit(Prague.Instance);
        worldState.CommitTree(1);

        Hash256 fullHash = worldState.StateRoot;
        Assert.That(fullHash, Is.Not.EqualTo(emptyHash));

        if (overwriteBeforeDelete)
        {
            for (int i = 0; i < numItems; i++) worldState.Set(new StorageCell(TestItem.AddressA, (UInt256)i), (UInt256)999);
            worldState.Commit(Prague.Instance, commitRoots: false);
        }

        for (int i = 0; i < numItems; i++)
        {
            worldState.Set(new StorageCell(TestItem.AddressA, (UInt256)i), (UInt256)0);
        }
        worldState.Commit(Prague.Instance);
        worldState.CommitTree(2);

        Hash256 clearedHash = worldState.StateRoot;

        Assert.That(clearedHash, Is.EqualTo(emptyHash));
    }

    [Test]
    public void Set_empty_value_for_storage_cell_with_read_clears_data()
    {
        using Context ctx = new(useFlat, setInitialState: false);
        IWorldState worldState = ctx.StateProvider;
        using IDisposable disposable = worldState.BeginScope(IWorldState.PreGenesis);
        worldState.CreateAccount(TestItem.AddressA, 1);
        worldState.Commit(Prague.Instance);
        worldState.CommitTree(0);
        Hash256 emptyHash = worldState.StateRoot;

        worldState.Set(new StorageCell(TestItem.AddressA, 1), new UInt256(_values[11], isBigEndian: true));
        worldState.Set(new StorageCell(TestItem.AddressA, 2), new UInt256(_values[12], isBigEndian: true));
        worldState.Commit(Prague.Instance);
        worldState.CommitTree(1);

        Hash256 fullHash = worldState.StateRoot;
        Assert.That(fullHash, Is.Not.EqualTo(emptyHash));

        worldState.Get(new StorageCell(TestItem.AddressA, 1), out _);
        worldState.Get(new StorageCell(TestItem.AddressA, 2), out _);
        worldState.Set(new StorageCell(TestItem.AddressA, 1), (UInt256)0);
        worldState.Set(new StorageCell(TestItem.AddressA, 2), (UInt256)0);
        worldState.Commit(Prague.Instance);
        worldState.CommitTree(2);

        Hash256 clearedHash = worldState.StateRoot;

        Assert.That(clearedHash, Is.EqualTo(emptyHash));
    }

    [Test]
    public void Set_pushes_slot_trie_warm_hint_only_from_populator([Values] bool populator)
    {
        PreBlockCaches caches = new(TestPreBlockCachesConfig.Small);
        IWorldStateScopeProvider.IScope mainScope = Substitute.For<IWorldStateScopeProvider.IScope>();
        caches.MainScope = mainScope;

        using Context ctx = new(useFlat, preBlockCaches: populator ? caches : null);
        caches.MainScope = null;
        StorageCell first = new(ctx.Address1, 42);
        ctx.StateProvider.Set(first, UInt256.One);
        ctx.StateProvider.Set(new StorageCell(ctx.Address1, 43), UInt256.One);
        ctx.StateProvider.Set(first, (UInt256)2);

        if (populator)
            mainScope.Received(2).HintWarmSlot(ctx.Address1, (UInt256)42);
        else
            mainScope.DidNotReceiveWithAnyArgs().HintWarmSlot(null!, default);
    }

    [Test]
    public void Recreated_removed_account_writes_its_slots_in_one_storage_batch_over_empty_storage()
    {
        using Context ctx = new(useFlat, setInitialState: false, trackWrittenData: true);
        WorldState worldState = ctx.StateProvider;
        Address address = ctx.Address1;
        StorageCell stale = new(address, 1);
        StorageCell written = new(address, 2);
        BlockHeader parent;
        using (worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(address, 0);
            worldState.Set(stale, (UInt256)7);
            worldState.Commit(Frontier.Instance);
            worldState.CommitTree(1);
            parent = Build.A.BlockHeader.WithNumber(1).WithStateRoot(worldState.StateRoot).TestObject;
        }

        IWorldState expectedState = TestWorldStateFactory.CreateForTest();
        Hash256 expectedRoot;
        using (expectedState.BeginScope(IWorldState.PreGenesis))
        {
            expectedState.CreateAccount(address, 1);
            expectedState.Set(written, (UInt256)5);
            expectedState.Commit(London.Instance);
            expectedState.CommitTree(2);
            expectedRoot = expectedState.StateRoot;
        }

        using (worldState.BeginScope(parent))
        {
            worldState.AddToBalance(address, UInt256.Zero, London.Instance);
            worldState.Commit(London.Instance, commitRoots: false);
            worldState.AddToBalanceAndCreateIfNotExists(address, UInt256.One, London.Instance);
            worldState.Set(written, (UInt256)5);
            worldState.Commit(London.Instance, commitRoots: false);

            ctx.WrittenData.Clear();
            worldState.Commit(London.Instance);
            worldState.CommitTree(2);
            worldState.Get(stale, out UInt256 staleValue);
            worldState.Get(written, out UInt256 writtenValue);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.WrittenData.StorageBatchedTwice, Is.Empty);
                Assert.That(staleValue, Is.EqualTo(UInt256.Zero));
                Assert.That(writtenValue, Is.EqualTo((UInt256)5));
                Assert.That(worldState.StateRoot, Is.EqualTo(expectedRoot));
            }
        }
    }

    [Test]
    public void Removed_account_storage_reads_zero_and_its_recreation_stores_a_rewrite_of_the_old_value([Values] bool readAfterRemoval)
    {
        using Context ctx = new(useFlat, setInitialState: false);
        WorldState worldState = ctx.StateProvider;
        Address address = ctx.Address1;
        StorageCell cell = new(address, 1);
        StorageCell untouched = new(address, 2);
        BlockHeader parent;
        using (worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(address, 0);
            worldState.Set(cell, (UInt256)7);
            worldState.Set(untouched, (UInt256)9);
            worldState.Commit(Frontier.Instance);
            worldState.CommitTree(1);
            parent = Build.A.BlockHeader.WithNumber(1).WithStateRoot(worldState.StateRoot).TestObject;
        }

        IWorldState expectedState = TestWorldStateFactory.CreateForTest();
        Hash256 expectedRoot;
        using (expectedState.BeginScope(IWorldState.PreGenesis))
        {
            expectedState.CreateAccount(address, 1);
            expectedState.Set(cell, (UInt256)7);
            expectedState.Commit(London.Instance);
            expectedState.CommitTree(2);
            expectedRoot = expectedState.StateRoot;
        }

        using (worldState.BeginScope(parent))
        {
            worldState.AddToBalance(address, UInt256.Zero, London.Instance);
            worldState.Commit(London.Instance, commitRoots: false);
            UInt256 valueAfterRemoval = UInt256.Zero;
            if (readAfterRemoval) worldState.Get(cell, out valueAfterRemoval);
            worldState.AddToBalanceAndCreateIfNotExists(address, UInt256.One, London.Instance);
            worldState.Set(cell, (UInt256)7);
            worldState.Commit(London.Instance);
            worldState.CommitTree(2);
            worldState.Get(cell, out UInt256 value);
            worldState.Get(untouched, out UInt256 untouchedValue);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(valueAfterRemoval, Is.EqualTo(UInt256.Zero));
                Assert.That(value, Is.EqualTo((UInt256)7));
                Assert.That(untouchedValue, Is.EqualTo(UInt256.Zero));
                Assert.That(worldState.StateRoot, Is.EqualTo(expectedRoot));
            }
        }
    }

    internal class Context : IDisposable
    {
        public WorldState StateProvider { get; }
        internal WrittenData WrittenData = null;
        private readonly IContainer _container;
        private readonly IDisposable _initialScope;

        public readonly Address Address1 = new(Keccak.Compute("1"));
        public readonly Address Address2 = new(Keccak.Compute("2"));

        public Context(bool useFlat, PreBlockCaches preBlockCaches = null, bool setInitialState = true, bool trackWrittenData = false)
        {
            IWorldStateScopeProvider scopeProvider;
            if (useFlat)
            {
                (scopeProvider, _container) = TestWorldStateFactory.CreateFlatScopeProvider(UnavailableStateHeaderProvider.Instance);
            }
            else
            {
                scopeProvider = new TrieStoreScopeProvider(
                    TestTrieStoreFactory.Build(new MemDb(), LimboLogs.Instance),
                    new MemDb(), UnavailableStateHeaderProvider.Instance, LimboLogs.Instance);
            }

            if (preBlockCaches is not null)
            {
                scopeProvider = new PrewarmerScopeProvider(scopeProvider, new PrewarmerState(preBlockCaches, isPrewarmer: true), LimboLogs.Instance);
            }

            if (trackWrittenData)
            {
                WrittenData = new WrittenData(
                    new ConcurrentDictionary<Address, Account>(),
                    new ConcurrentDictionary<StorageCell, byte[]>(),
                    new ConcurrentDictionary<Address, bool>(),
                    new ConcurrentDictionary<Address, bool>()
                );
                scopeProvider = new WritesInterceptor(scopeProvider, WrittenData);
            }

            StateProvider = new WorldState(scopeProvider, LogManager);
            if (setInitialState)
            {
                _initialScope = StateProvider.BeginScope(IWorldState.PreGenesis);
                StateProvider.CreateAccount(Address1, 0);
                StateProvider.CreateAccount(Address2, 0);
                StateProvider.Commit(Frontier.Instance);
            }
        }

        public void Dispose()
        {
            try
            {
                _initialScope?.Dispose();
            }
            finally
            {
                _container?.Dispose();
            }
        }
    }

    internal record WrittenData(
        ConcurrentDictionary<Address, Account> Accounts,
        ConcurrentDictionary<StorageCell, byte[]> Slots,
        ConcurrentDictionary<Address, bool> SelfDestructed,
        ConcurrentDictionary<Address, bool> StorageBatchedTwice)
    {
        public void Clear()
        {
            Accounts.Clear();
            Slots.Clear();
            SelfDestructed.Clear();
            StorageBatchedTwice.Clear();
        }
    }

    private class WritesInterceptor(IWorldStateScopeProvider scopeProvider, WrittenData writtenData) : IWorldStateScopeProvider
    {

        public bool HasRoot(BlockHeader baseBlock) => scopeProvider.HasRoot(baseBlock);

        public bool HasStateForTargetBlock(BlockHeader targetBlock) => scopeProvider.HasStateForTargetBlock(targetBlock);

        public bool TryBeginScopeAtTarget(BlockHeader targetBlock, LocalMetrics metrics, out IWorldStateScopeProvider.IScope scope)
        {
            if (!scopeProvider.TryBeginScopeAtTarget(targetBlock, metrics, out IWorldStateScopeProvider.IScope baseScope))
            {
                scope = null;
                return false;
            }

            scope = new ScopeDecorator(baseScope, writtenData);
            return true;
        }

        public bool TryBeginScope(BlockHeader baseBlock, LocalMetrics metrics, out IWorldStateScopeProvider.IScope scope)
        {
            scope = new ScopeDecorator(scopeProvider.BeginScope(baseBlock, metrics), writtenData);
            return true;
        }

        private class ScopeDecorator(IWorldStateScopeProvider.IScope baseScope, WrittenData writtenData) : IWorldStateScopeProvider.IScope
        {
            public void Dispose() => baseScope.Dispose();

            public Hash256 RootHash => baseScope.RootHash;

            public void UpdateRootHash() => baseScope.UpdateRootHash();

            public Account Get(Address address) => baseScope.Get(address);

            public void HintGet(Address address, Account account) => baseScope.HintGet(address, account);

            public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink sink = null)
                => baseScope.HintBal(bal, sink);

            public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken)
                => baseScope.ApplyBal(bal, cancellationToken);

            public IWorldStateScopeProvider.ICodeDb CodeDb => baseScope.CodeDb;

            public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address) => baseScope.CreateStorageTree(address);

            public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum) => new WriteBatchDecorator(baseScope.StartWriteBatch(estimatedAccountNum), writtenData);

            public void Commit(ulong blockNumber) => baseScope.Commit(blockNumber);
        }

        private class WriteBatchDecorator(
            IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch,
            WrittenData writtenData
        )
            : IWorldStateScopeProvider.IWorldStateWriteBatch
        {
            private readonly HashSet<Address> _storageBatches = [];

            public void Dispose() => writeBatch.Dispose();

            public event EventHandler<IWorldStateScopeProvider.AccountUpdated> OnAccountUpdated
            {
                add => writeBatch.OnAccountUpdated += value;
                remove => writeBatch.OnAccountUpdated -= value;
            }

            public void Set(Address key, Account account) => writeBatch.Set(key, account);

            public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries)
            {
                if (!_storageBatches.Add(key)) writtenData.StorageBatchedTwice[key] = true;
                return new StorageWriteBatchDecorator(writeBatch.CreateStorageWriteBatch(key, estimatedEntries), key, writtenData);
            }
        }

        private class StorageWriteBatchDecorator(
            IWorldStateScopeProvider.IStorageWriteBatch baseStorageBatch,
            Address address,
            WrittenData writtenData
        ) : IWorldStateScopeProvider.IStorageWriteBatch
        {
            public void Dispose() => baseStorageBatch?.Dispose();

            public void Set(in UInt256 index, in UInt256 value)
            {
                baseStorageBatch.Set(in index, value);
                writtenData.Slots[new StorageCell(address, index)] = value.ToMinimalBigEndian();
            }

            public void Clear()
            {
                baseStorageBatch.Clear();
                writtenData.SelfDestructed[address] = true;
            }
        }
    }

    public enum RoundBoundary
    {
        None,
        ResetKeepingBlockChanges,
        ReadOnlyCommit,
        CommitAfterWrite,
    }

    public enum StorageClearRollback
    {
        Snapshot,
        ResetKeepingBlockChanges,
    }

    private sealed class ReadCollectingStorageTracer : IWorldStateTracer
    {
        public System.Collections.Generic.List<StorageCell> Reads { get; } = [];
        public System.Collections.Generic.List<(StorageCell Cell, byte[] Before, byte[] After)> Changes { get; } = [];
        public List<Address> Clears { get; } = [];
        public bool CancelOnClear { get; init; }
        public bool CancelOnRead { get; init; }
        public bool CancelOnChange { get; init; }
        public List<(StorageCell Cell, byte[] Value)> Restores { get; } = [];

        public bool IsTracingState => false;
        public bool IsTracingStorage => true;

        public void ReportBalanceChange(Address address, UInt256? before, UInt256? after) { }
        public void ReportCodeChange(Address address, ReadOnlyMemory<byte> before, ReadOnlyMemory<byte> after) { }
        public void ReportNonceChange(Address address, UInt256? before, UInt256? after) { }
        public void ReportAccountRead(Address address) { }
        public void ReportStorageChange(in StorageCell storageCell, byte[] before, byte[] after)
        {
            if (CancelOnChange) throw new OperationCanceledException();
            Changes.Add((storageCell, before, after));
        }
        public void ReportStorageRead(in StorageCell storageCell)
        {
            if (CancelOnRead) throw new OperationCanceledException();
            Reads.Add(storageCell);
        }
        public void ReportStorageClear(Address address)
        {
            if (CancelOnClear) throw new OperationCanceledException();
            Clears.Add(address);
        }
        public void ReportStorageRestore(in StorageCell storageCell, byte[] value) => Restores.Add((storageCell, value));
    }
}
