// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Reflection;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

public class EthereumGasPolicyTests
{
    /// <summary>A cell warmed after a snapshot must read cold again once that snapshot is restored.</summary>
    [Test]
    public void Reverted_warm_up_is_cold_again()
    {
        StorageCell cell = new(TestItem.AddressA, UInt256.One);
        StorageCell other = new(TestItem.AddressB, UInt256.One);
        using StackAccessTracker tracker = new();

        tracker.TakeSnapshot();
        tracker.WarmUp(in cell);

        // Read it twice: the second read is the one served from the memo.
        Assert.That(tracker.IsCold(in cell), Is.False);
        Assert.That(tracker.IsCold(in cell), Is.False);

        tracker.Restore();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracker.IsCold(in cell), Is.True, "the warm-up was reverted");
            Assert.That(tracker.IsCold(in other), Is.True);
        }
    }

    [Test]
    public void Slot_cache_tracks_removals_through_the_exposed_journal([Values(0, 1, 17)] int index)
    {
        using StackAccessTracker tracker = new();
        JournalSet<StorageCell> cells = tracker.AccessedStorageCells;
        StorageCell cell = new(TestItem.AddressA, (UInt256)index);
        StorageCell collision = new(TestItem.AddressA, new UInt256((ulong)index, 1, 0, 0));
        tracker.WarmUp(new StorageCell(TestItem.AddressB, UInt256.One));
        int snapshot = cells.TakeSnapshot();
        tracker.WarmUp(in cell);
        Assert.That(tracker.WarmUp(in collision), Is.True);
        tracker.WarmUp(in cell);
        cells.Restore(snapshot);
        Assert.That(tracker.IsCold(in cell), Is.True);
        tracker.WarmUp(in cell);
        cells.Clear();
        Assert.That(tracker.WarmUp(in cell), Is.True);
    }

    [Test]
    public void Wrapped_slot_positions_fall_back_to_the_live_journal()
    {
        using StackAccessTracker tracker = new();
        JournalSet<StorageCell> cells = tracker.AccessedStorageCells;
        for (int i = 0; i <= ushort.MaxValue; i++) cells.Add(new StorageCell(TestItem.AddressA, (UInt256)i));
        int snapshot = cells.TakeSnapshot();
        StorageCell first = new(TestItem.AddressA, new UInt256(0, 1, 0, 0));
        StorageCell second = new(TestItem.AddressA, new UInt256(0, 2, 0, 0));
        foreach ((StorageCell cell, bool expected) in new[] { (first, true), (second, true), (first, false) })
            Assert.That(tracker.WarmUp(in cell), Is.EqualTo(expected));
        cells.Restore(snapshot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracker.IsCold(in first), Is.True);
            Assert.That(tracker.IsCold(in second), Is.True);
        }
    }

    /// <summary>Warm state of slots above the low-slot bitmaps must follow a restore, also when they outnumber the position hints.</summary>
    [Test]
    public void Restore_makes_only_the_later_high_slots_cold_again([Values(1, 600)] int count)
    {
        using StackAccessTracker tracker = new();
        StorageCell[] earlier = HighSlots(0, count);
        StorageCell[] later = HighSlots(count, count);
        int coldEarlier = 0;
        foreach (StorageCell cell in earlier) coldEarlier += tracker.WarmUp(in cell) ? 1 : 0;
        tracker.TakeSnapshot();
        int coldLater = 0;
        foreach (StorageCell cell in later) coldLater += tracker.WarmUp(in cell) ? 1 : 0;
        int warmBeforeRestore = CountWarm(tracker, earlier) + CountWarm(tracker, later);

        tracker.Restore();

        Assert.That((coldEarlier, coldLater, warmBeforeRestore, CountWarm(tracker, earlier), CountWarm(tracker, later)),
            Is.EqualTo((count, count, 2 * count, count, 0)));

        static StorageCell[] HighSlots(int start, int count)
        {
            StorageCell[] cells = new StorageCell[count];
            for (int i = 0; i < count; i++) cells[i] = new StorageCell(TestItem.AddressA, (UInt256)(ulong)(1_000 + start + i));
            return cells;
        }

        static int CountWarm(in StackAccessTracker tracker, StorageCell[] cells)
        {
            int warm = 0;
            foreach (StorageCell cell in cells) warm += tracker.IsCold(in cell) ? 0 : 1;
            return warm;
        }
    }

    [Test]
    public void Address_hints_respect_journal_removals_and_value_equal_addresses()
    {
        using StackAccessTracker tracker = new();
        Address first = Address.FromNumber(1);
        Address collision = Address.FromNumber(17);
        JournalSet<AddressAsKey> addresses = tracker.AccessedAddresses;
        tracker.WarmUp(first);
        int snapshot = addresses.TakeSnapshot();
        foreach (bool expected in new[] { true, false })
            Assert.That(tracker.WarmUp(collision), Is.EqualTo(expected));
        addresses.Restore(snapshot);
        Assert.That(tracker.WarmUp(collision), Is.True);
        Address alias = Address.FromNumber(1);
        Assert.That(tracker.WarmUp(alias), Is.False);
        addresses.Clear();
        Assert.That(tracker.WarmUp(first), Is.True);
    }

    /// <summary>Returning a tracker to the pool must drop the remembered warm cell, or the next rental
    /// serves a cold cell as warm across a transaction boundary — a genuinely cold SLOAD charged 100
    /// instead of 2100.</summary>
    /// <remarks>The thread-local pool reuses the same tracking state on the next rental.</remarks>
    [Test]
    public void Pooled_reset_drops_the_remembered_cell([Values(1, 1_000)] int slot)
    {
        StorageCell cell = new(TestItem.AddressA, (UInt256)(ulong)slot);
        object returnedState;
        using (StackAccessTracker first = new())
        {
            returnedState = first.AccessedAddresses;
            first.WarmUp(in cell);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.IsCold(in cell), Is.False, "sets the memo");
                Assert.That(first.WarmUp(TestItem.AddressA), Is.True);
            }
        }

        using StackAccessTracker second = new();
        // Without this the assertions below also hold for a fresh state, so they could not fail if the
        // reuse they claim to exercise ever stopped happening.
        Assert.That(second.AccessedAddresses, Is.SameAs(returnedState), "precondition: the pool reused the state");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.IsCold(in cell), Is.True, "a pooled reset must forget the warm cell");
            Assert.That(second.WarmUp(TestItem.AddressA), Is.True, "a pooled reset must forget the warm address");
        }
    }

    /// <summary>The memo must answer for the cell it remembers, not for a different one.</summary>
    [Test]
    public void Warm_cell_does_not_make_other_cells_warm()
    {
        StorageCell warm = new(TestItem.AddressA, UInt256.One);
        StorageCell sameAddressOtherSlot = new(TestItem.AddressA, new UInt256(2));
        StorageCell otherAddressSameSlot = new(TestItem.AddressB, UInt256.One);
        using StackAccessTracker tracker = new();

        tracker.WarmUp(in warm);
        Assert.That(tracker.IsCold(in warm), Is.False);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracker.IsCold(in sameAddressOtherSlot), Is.True);
            Assert.That(tracker.IsCold(in otherAddressSameSlot), Is.True);
            Assert.That(tracker.IsCold(in warm), Is.False, "still warm after the misses");
        }
    }

    [Test]
    public void Address_warm_up_matches_by_value_in_insertion_order()
    {
        using StackAccessTracker tracker = new();
        Assert.That(tracker.WarmUp(TestItem.AddressA), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracker.WarmUp(new Address(TestItem.AddressA.Bytes)), Is.False, "an equal instance is warm");
            Assert.That(tracker.WarmUp(TestItem.AddressB), Is.True, "another address is still cold");
            Assert.That(tracker.WarmUp(TestItem.AddressA), Is.False, "and the first stays warm");
            Assert.That(tracker.AccessedAddresses.Select(static key => key.Value), Is.EqualTo(new[] { TestItem.AddressA, TestItem.AddressB }));
        }
    }

    /// <summary>
    /// Unwinding nested frames one at a time keeps each parent's accesses and drops the unwound frame's, unless
    /// access is traced, when every access stays warm so the generated access list covers it.
    /// </summary>
    /// <remarks>Each frame holds its own copy of the tracker over one shared state, as the VM's frames do.</remarks>
    [Test]
    public void Nested_frame_restore_preserves_parent_accesses([Values(1, 4, 16)] int depth, [Values] bool tracing)
    {
        using StackAccessTracker parent = new(tracing);
        parent.WarmUp(TestItem.AddressA);
        StackAccessTracker[] frames = new StackAccessTracker[depth];
        Address[] addresses = new Address[depth];
        StorageCell[] cells = new StorageCell[depth];
        for (int level = 0; level < depth; level++)
        {
            byte[] bytes = new byte[20];
            bytes[19] = (byte)(level + 1);
            addresses[level] = new Address(bytes);
            cells[level] = new StorageCell(addresses[level], (UInt256)(uint)level);
            frames[level] = parent;
            frames[level].TakeSnapshot();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(frames[level].WarmUp(addresses[level]), Is.True);
                Assert.That(frames[level].WarmUp(addresses[level]), Is.False);
                Assert.That(frames[level].WarmUp(in cells[level]), Is.True);
                Assert.That(frames[level].WarmUp(in cells[level]), Is.False);
            }
        }

        for (int level = depth - 1; level >= 0; level--)
        {
            frames[level].Restore();
            for (int entry = 0; entry < depth; entry++)
            {
                bool expectedCold = !tracing && entry >= level;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(parent.IsCold(addresses[entry]), Is.EqualTo(expectedCold), $"address {entry}, restored level {level}");
                    Assert.That(parent.IsCold(in cells[entry]), Is.EqualTo(expectedCold), $"cell {entry}, restored level {level}");
                }
            }
            Assert.That(parent.WarmUp(TestItem.AddressA), Is.False);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parent.WarmUp(addresses[^1]), Is.EqualTo(!tracing));
            Assert.That(parent.WarmUp(in cells[^1]), Is.EqualTo(!tracing));
        }
    }

    [Test]
    public void Memory_cost_preserves_preexpanded_range_and_full_width_validation(
        [Values(0UL, 1UL, 31UL, 32UL, 33UL, ulong.MaxValue)] ulong offset,
        [Values(0UL, 1UL, 32UL, 64UL)] ulong length, [Values] bool highLimb,
        [Values] bool wideLength)
    {
        EvmPooledMemory memory = new();
        memory.CalculateMemoryCost(UInt256.Zero, 64, out _);
        UInt256 position = new(offset, highLimb ? 1UL : 0UL, 0, 0);
        UInt256 uint256Length = length;
        EthereumGasPolicy gas = EthereumGasPolicy.FromULong(0);

        bool success = wideLength
            ? EthereumGasPolicy.UpdateMemoryCost(ref gas, in position, in uint256Length, ref memory)
            : EthereumGasPolicy.UpdateMemoryCost(ref gas, in position, length, ref memory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.EqualTo(length == 0 || (!highLimb && offset <= 64 && length <= 64 - offset)));
            Assert.That(EthereumGasPolicy.GetRemainingGas(in gas), Is.Zero);
        }
    }

    [Test]
    public void Memory_cost_rejects_full_width_length(
        [Values] bool maxOffset, [Values(0UL, ulong.MaxValue)] ulong availableGas)
    {
        EvmPooledMemory memory = new();
        memory.CalculateMemoryCost(UInt256.Zero, 64, out _);
        UInt256 position = maxOffset ? UInt256.MaxValue : UInt256.Zero;
        UInt256 length = new(0, 1, 0, 0);
        EthereumGasPolicy gas = EthereumGasPolicy.FromULong(availableGas);

        bool success = EthereumGasPolicy.UpdateMemoryCost(ref gas, in position, in length, ref memory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.False);
            Assert.That(memory.Size, Is.EqualTo(64));
            Assert.That(EthereumGasPolicy.GetRemainingGas(in gas), Is.EqualTo(availableGas));
        }
    }

    [Test, Combinatorial]
    public void Specialized_account_access_matches_dynamic_policy_without_reading_fork_flags(
        [Values] bool eip8038,
        [Values] bool hotAndCold,
        [Values] bool prewarm,
        [Values(AccountAccessKind.Default, AccountAccessKind.SelfDestructBeneficiary)] AccountAccessKind kind,
        [Values(0UL, 100UL, 2600UL, 10000UL)] ulong availableGas)
    {
        IReleaseSpec spec = CreateAccessSpec(hotAndCold, eip8038);
        using StackAccessTracker dynamicTracker = new();
        using StackAccessTracker specializedTracker = new();
        if (prewarm)
        {
            dynamicTracker.WarmUp(TestItem.AddressC);
            specializedTracker.WarmUp(TestItem.AddressC);
        }
        EthereumGasPolicy dynamicGas = EthereumGasPolicy.FromULong(availableGas);
        EthereumGasPolicy specializedGas = EthereumGasPolicy.FromULong(availableGas);
        bool expected = EthereumGasPolicy.TryConsumeAccountAccessGas(ref dynamicGas, spec, in dynamicTracker, TestItem.AddressC, kind);
        spec.ClearReceivedCalls();

        bool actual = (hotAndCold, eip8038) switch
        {
            (true, true) => EthereumGasPolicy.TryConsumeAccountAccessGas<OnFlag, OnFlag>(ref specializedGas, spec, in specializedTracker, TestItem.AddressC, kind),
            (true, false) => EthereumGasPolicy.TryConsumeAccountAccessGas<OnFlag, OffFlag>(ref specializedGas, spec, in specializedTracker, TestItem.AddressC, kind),
            (false, true) => EthereumGasPolicy.TryConsumeAccountAccessGas<OffFlag, OnFlag>(ref specializedGas, spec, in specializedTracker, TestItem.AddressC, kind),
            (false, false) => EthereumGasPolicy.TryConsumeAccountAccessGas<OffFlag, OffFlag>(ref specializedGas, spec, in specializedTracker, TestItem.AddressC, kind),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            AssertGasMatches(in specializedGas, in dynamicGas);
            Assert.That(specializedTracker.IsCold(TestItem.AddressC), Is.EqualTo(dynamicTracker.IsCold(TestItem.AddressC)));
        }
        _ = spec.DidNotReceive().IsEip8038Enabled;
        _ = spec.DidNotReceive().UseHotAndColdStorage;
    }

    [Test, Combinatorial]
    public void Specialized_storage_access_matches_dynamic_policy_without_reading_fork_flags(
        [Values] bool eip8038,
        [Values] bool hotAndCold,
        [Values] bool prewarm,
        [Values(StorageAccessType.SLOAD, StorageAccessType.SSTORE)] StorageAccessType kind,
        [Values(0UL, 100UL, 2099UL, 2100UL)] ulong availableGas)
    {
        IReleaseSpec spec = CreateAccessSpec(hotAndCold, eip8038);
        StorageCell cell = new(TestItem.AddressC, 1);
        using StackAccessTracker dynamicTracker = new();
        using StackAccessTracker specializedTracker = new();
        if (prewarm)
        {
            dynamicTracker.WarmUp(in cell);
            specializedTracker.WarmUp(in cell);
        }
        EthereumGasPolicy dynamicGas = EthereumGasPolicy.FromULong(availableGas);
        EthereumGasPolicy specializedGas = EthereumGasPolicy.FromULong(availableGas);
        bool expected = EthereumGasPolicy.TryConsumeStorageAccessGas(ref dynamicGas, in dynamicTracker, in cell, kind, spec);
        spec.ClearReceivedCalls();

        bool actual = (hotAndCold, eip8038) switch
        {
            (true, true) => EthereumGasPolicy.TryConsumeStorageAccessGas<OnFlag, OnFlag>(ref specializedGas, in specializedTracker, in cell, kind, spec),
            (true, false) => EthereumGasPolicy.TryConsumeStorageAccessGas<OnFlag, OffFlag>(ref specializedGas, in specializedTracker, in cell, kind, spec),
            (false, true) => EthereumGasPolicy.TryConsumeStorageAccessGas<OffFlag, OnFlag>(ref specializedGas, in specializedTracker, in cell, kind, spec),
            (false, false) => EthereumGasPolicy.TryConsumeStorageAccessGas<OffFlag, OffFlag>(ref specializedGas, in specializedTracker, in cell, kind, spec),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            AssertGasMatches(in specializedGas, in dynamicGas);
            Assert.That(specializedTracker.IsCold(in cell), Is.EqualTo(dynamicTracker.IsCold(in cell)));
        }
        _ = spec.DidNotReceive().IsEip8038Enabled;
        _ = spec.DidNotReceive().UseHotAndColdStorage;
    }

    [Test, Combinatorial]
    public void Specialized_net_metered_sstore_matches_dynamic_policy_without_reading_fork_flags(
        [Values] bool eip8038,
        [Values(0UL, 100UL, 2200UL, 100000UL)] ulong availableGas)
    {
        IReleaseSpec spec = CreateGasCostSpec(eip8038);
        EthereumGasPolicy dynamicGas = EthereumGasPolicy.FromULong(availableGas);
        EthereumGasPolicy specializedGas = dynamicGas;
        bool expected = NetMeteredDynamic(ref dynamicGas, spec);
        spec.ClearReceivedCalls();
        bool actual = eip8038
            ? EthereumGasPolicy.TryConsumeNetMeteredSStoreGas<OnFlag>(ref specializedGas, spec)
            : EthereumGasPolicy.TryConsumeNetMeteredSStoreGas<OffFlag>(ref specializedGas, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            AssertGasMatches(in specializedGas, in dynamicGas);
        }
        _ = spec.DidNotReceive().IsEip8038Enabled;
    }

    [Test, Combinatorial]
    public void Specialized_storage_write_matches_dynamic_policy_without_reading_fork_flags(
        [Values] bool eip8037, [Values] bool slotCreation, [Values] bool eip8038,
        [Values(0UL, 100UL, 20000UL, 100000UL)] ulong availableGas)
    {
        IReleaseSpec spec = CreateGasCostSpec(eip8038);
        EthereumGasPolicy dynamicGas = EthereumGasPolicy.FromULong(availableGas);
        EthereumGasPolicy specializedGas = dynamicGas;
        bool expected = StorageWriteDynamic(ref dynamicGas, spec, eip8037, slotCreation);
        spec.ClearReceivedCalls();
        bool actual = StorageWriteSpecialized(ref specializedGas, spec, eip8037, slotCreation, eip8038);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            AssertGasMatches(in specializedGas, in dynamicGas);
        }
        _ = spec.DidNotReceive().IsEip8038Enabled;
    }

    // The net-metered charge has no non-generic form on the policy, so reach the interface default.
    private static bool NetMeteredDynamic<TPolicy>(ref TPolicy gas, IReleaseSpec spec)
        where TPolicy : struct, IGasPolicy<TPolicy> => TPolicy.TryConsumeNetMeteredSStoreGas(ref gas, spec);

    private static bool StorageWriteDynamic(ref EthereumGasPolicy gas, IReleaseSpec spec, bool eip8037, bool slotCreation) =>
        (eip8037, slotCreation) switch
        {
            (true, true) => EthereumGasPolicy.TryConsumeStorageWrite<OnFlag, OnFlag>(ref gas, spec),
            (true, false) => EthereumGasPolicy.TryConsumeStorageWrite<OnFlag, OffFlag>(ref gas, spec),
            (false, true) => EthereumGasPolicy.TryConsumeStorageWrite<OffFlag, OnFlag>(ref gas, spec),
            (false, false) => EthereumGasPolicy.TryConsumeStorageWrite<OffFlag, OffFlag>(ref gas, spec),
        };

    private static bool StorageWriteSpecialized(ref EthereumGasPolicy gas, IReleaseSpec spec, bool eip8037, bool slotCreation, bool eip8038) =>
        (eip8037, slotCreation, eip8038) switch
        {
            (true, true, true) => EthereumGasPolicy.TryConsumeStorageWrite<OnFlag, OnFlag, OnFlag>(ref gas, spec),
            (true, true, false) => EthereumGasPolicy.TryConsumeStorageWrite<OnFlag, OnFlag, OffFlag>(ref gas, spec),
            (true, false, true) => EthereumGasPolicy.TryConsumeStorageWrite<OnFlag, OffFlag, OnFlag>(ref gas, spec),
            (true, false, false) => EthereumGasPolicy.TryConsumeStorageWrite<OnFlag, OffFlag, OffFlag>(ref gas, spec),
            (false, true, true) => EthereumGasPolicy.TryConsumeStorageWrite<OffFlag, OnFlag, OnFlag>(ref gas, spec),
            (false, true, false) => EthereumGasPolicy.TryConsumeStorageWrite<OffFlag, OnFlag, OffFlag>(ref gas, spec),
            (false, false, true) => EthereumGasPolicy.TryConsumeStorageWrite<OffFlag, OffFlag, OnFlag>(ref gas, spec),
            (false, false, false) => EthereumGasPolicy.TryConsumeStorageWrite<OffFlag, OffFlag, OffFlag>(ref gas, spec),
        };

    // The costs have to agree with the flag: SpecGasCosts folds NetMeteredSStoreCost to Free under
    // EIP-8038, and that is the invariant the specialized forms rely on.
    private static IReleaseSpec CreateGasCostSpec(bool eip8038)
    {
        IReleaseSpec source = eip8038 ? Amsterdam.Instance : Osaka.Instance;
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.IsEip8038Enabled.Returns(eip8038);
        spec.GasCosts.Returns(source.GasCosts);
        return spec;
    }

    private static IReleaseSpec CreateAccessSpec(bool hotAndCold, bool eip8038)
    {
        IReleaseSpec spec = ReleaseSpecSubstitute.Create();
        spec.UseHotAndColdStorage.Returns(hotAndCold);
        spec.IsEip8038Enabled.Returns(eip8038);
        spec.Precompiles.Returns(((IReleaseSpec)Cancun.Instance).Precompiles);
        return spec;
    }

    private static void AssertGasMatches(in EthereumGasPolicy actual, in EthereumGasPolicy expected)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(EthereumGasPolicy.GetRemainingGas(in actual), Is.EqualTo(EthereumGasPolicy.GetRemainingGas(in expected)));
        }
    }

    [Test, Combinatorial]
    public void Specialized_child_reservation_matches_dynamic_policy(
        [Values] bool eip150, [Values] bool create,
        [Values(0UL, 1UL, 63UL, 64UL, 65UL)] ulong availableGas,
        [Values(0UL, 63UL, 64UL, ulong.MaxValue)] ulong requestedGas,
        [Values] bool exceedsUint64)
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.Use63Over64Rule.Returns(eip150);
        EthereumGasPolicy dynamicGas = EthereumGasPolicy.FromULong(availableGas);
        EthereumGasPolicy specializedGas = dynamicGas;
        UInt256 request = exceedsUint64 ? UInt256.MaxValue : requestedGas;
        bool expected = create
            ? EthereumGasPolicy.TryReserveChildGas(ref dynamicGas, spec, out ulong expectedChild)
            : EthereumGasPolicy.TryReserveChildGas(ref dynamicGas, in request, spec, out expectedChild);
        spec.ClearReceivedCalls();
        bool actual = create
            ? eip150
                ? EthereumGasPolicy.TryReserveChildGas<OnFlag>(ref specializedGas, spec, out ulong actualChild)
                : EthereumGasPolicy.TryReserveChildGas<OffFlag>(ref specializedGas, spec, out actualChild)
            : eip150
                ? EthereumGasPolicy.TryReserveChildGas<OnFlag>(ref specializedGas, in request, spec, out actualChild)
                : EthereumGasPolicy.TryReserveChildGas<OffFlag>(ref specializedGas, in request, spec, out actualChild);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(actualChild, Is.EqualTo(expectedChild));
            AssertGasMatches(in specializedGas, in dynamicGas);
        }
        _ = spec.DidNotReceive().Use63Over64Rule;
    }

    [Test, Combinatorial]
    public void Specialized_create_charge_matches_dynamic_policy(
        [Values] bool eip8037, [Values] bool eip3860, [Values] bool eip8038, [Values] bool create2,
        [Values(0UL, 31999UL, 32000UL, 100000UL)] ulong availableGas, [Values(0UL, 5UL)] ulong words)
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.IsEip3860Enabled.Returns(eip3860);
        spec.IsEip8038Enabled.Returns(eip8038);
        EthereumGasPolicy dynamicGas = EthereumGasPolicy.FromULong(availableGas);
        EthereumGasPolicy specializedGas = dynamicGas;
        bool expected = ChargeCreateDynamic(ref dynamicGas, spec, eip8037, create2, words);
        spec.ClearReceivedCalls();
        bool actual = (eip3860, eip8038) switch
        {
            (true, true) => ChargeCreate<EvmInstructions.CreateSpec<OffFlag, OffFlag, OnFlag, Eip8038On, OffFlag, OffFlag>>(ref specializedGas, spec, eip8037, create2, words),
            (true, false) => ChargeCreate<EvmInstructions.CreateSpec<OffFlag, OffFlag, OnFlag, Eip8038Off, OffFlag, OffFlag>>(ref specializedGas, spec, eip8037, create2, words),
            (false, true) => ChargeCreate<EvmInstructions.CreateSpec<OffFlag, OffFlag, OffFlag, Eip8038On, OffFlag, OffFlag>>(ref specializedGas, spec, eip8037, create2, words),
            (false, false) => ChargeCreate<EvmInstructions.CreateSpec<OffFlag, OffFlag, OffFlag, Eip8038Off, OffFlag, OffFlag>>(ref specializedGas, spec, eip8037, create2, words),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            AssertGasMatches(in specializedGas, in dynamicGas);
        }
        _ = spec.DidNotReceive().IsEip3860Enabled;
        _ = spec.DidNotReceive().IsEip8038Enabled;
    }

    private static bool ChargeCreate<TSpec>(ref EthereumGasPolicy gas, IReleaseSpec spec, bool eip8037, bool create2, ulong words)
        where TSpec : struct, EvmInstructions.ICreateSpec =>
        (eip8037, create2) switch
        {
            (true, true) => TSpec.TryConsumeCreateGas<EthereumGasPolicy, OnFlag, EvmInstructions.OpCreate2>(ref gas, spec, words),
            (true, false) => TSpec.TryConsumeCreateGas<EthereumGasPolicy, OnFlag, EvmInstructions.OpCreate>(ref gas, spec, words),
            (false, true) => TSpec.TryConsumeCreateGas<EthereumGasPolicy, OffFlag, EvmInstructions.OpCreate2>(ref gas, spec, words),
            (false, false) => TSpec.TryConsumeCreateGas<EthereumGasPolicy, OffFlag, EvmInstructions.OpCreate>(ref gas, spec, words),
        };

    /// <summary>The policy's own spec-reading create charge, the oracle the specialized specs must match.</summary>
    private static bool ChargeCreateDynamic<TGasPolicy>(ref TGasPolicy gas, IReleaseSpec spec, bool eip8037, bool create2, ulong words)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy> =>
        (eip8037, create2) switch
        {
            (true, true) => TGasPolicy.TryConsumeCreateGas<OnFlag, EvmInstructions.OpCreate2>(ref gas, spec, words),
            (true, false) => TGasPolicy.TryConsumeCreateGas<OnFlag, EvmInstructions.OpCreate>(ref gas, spec, words),
            (false, true) => TGasPolicy.TryConsumeCreateGas<OffFlag, EvmInstructions.OpCreate2>(ref gas, spec, words),
            (false, false) => TGasPolicy.TryConsumeCreateGas<OffFlag, EvmInstructions.OpCreate>(ref gas, spec, words),
        };

    // Locks the TryConsumeDataCopyGas contract: the policy computes base access cost + per-word copy
    // cost internally, so any multidimensional policy can rely on (and re-categorize) the same total.
    [TestCase(false, 0UL, TestName = "CODECOPY/CALLDATACOPY/RETURNDATACOPY, empty")]
    [TestCase(false, 5UL, TestName = "CODECOPY/CALLDATACOPY/RETURNDATACOPY, 5 words")]
    [TestCase(true, 0UL, TestName = "EXTCODECOPY, empty")]
    [TestCase(true, 10UL, TestName = "EXTCODECOPY, 10 words")]
    public void ConsumeDataCopyGas_charges_base_access_plus_per_word_copy(bool isExternalCode, ulong words)
    {
        const ulong initial = 1_000_000;
        EthereumGasPolicy gas = EthereumGasPolicy.FromULong(initial);
        EthereumGasPolicy.TryConsumeDataCopyGas(ref gas, Cancun.Instance, isExternalCode, words);

        ulong baseCost = isExternalCode ? Cancun.Instance.GasCosts.ExtCodeCost : GasCostOf.VeryLow;
        ulong expected = baseCost + GasCostOf.Memory * words;
        Assert.That(initial - EthereumGasPolicy.GetRemainingGas(in gas), Is.EqualTo(expected));
    }

    [Test]
    public void Default_gas_policy_implementations_are_aggressively_inlined()
    {
        int defaultImplementations = 0;
        foreach (MethodInfo method in typeof(IGasPolicy<>).GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (method.IsAbstract) continue;

            defaultImplementations++;
            Assert.That(
                method.MethodImplementationFlags.HasFlag(MethodImplAttributes.AggressiveInlining),
                Is.True,
                $"{method} must carry [MethodImpl(MethodImplOptions.AggressiveInlining)]: without it, per-opcode gas " +
                "charges compile to real calls in no-dynamic-PGO regimes (e.g. the NativeAOT zkEVM guest).");
        }

        Assert.That(defaultImplementations, Is.GreaterThan(0));
    }

    [TestCase(0UL)]
    [TestCase(100UL)]
    public void ClearExecutionGas_preserves_state_gas_accounting(ulong executionGas)
    {
        EthereumGasPolicy gas = new()
        {
            Value = executionGas,
            StateReservoir = 50,
            StateGasUsed = 30,
            StateGasSpill = 20,
            StateGasSpillRefunded = 10,
        };

        EthereumGasPolicy.ClearExecutionGas(ref gas);

        Assert.That((gas.Value, gas.StateReservoir, gas.StateGasUsed, gas.StateGasSpill, gas.StateGasSpillRefunded),
            Is.EqualTo((0UL, 50L, 30L, 20L, 10L)));
    }

    [TestCase(29_999UL, false, 0UL)]
    [TestCase(30_000UL, false, 0UL)]
    [TestCase(213_599UL, false, 0UL)]
    [TestCase(213_600UL, true, 0UL)]
    [TestCase(213_601UL, true, 1UL)]
    public void CreateAvailableFromIntrinsic_checks_execution_and_state_gas(ulong gasLimit, bool expectedSuccess, ulong expectedRemaining)
    {
        EthereumGasPolicy intrinsic = new() { Value = 30_000, StateReservoir = 183_600 };

        bool success = EthereumGasPolicy.TryCreateAvailableFromIntrinsic(gasLimit, in intrinsic, Amsterdam.Instance, out EthereumGasPolicy available);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(success, Is.EqualTo(expectedSuccess));
            Assert.That(EthereumGasPolicy.GetRemainingGas(in available), Is.EqualTo(expectedRemaining));
            Assert.That(EthereumGasPolicy.GetStateReservoir(in available), Is.Zero);
            Assert.That(EthereumGasPolicy.GetStateGasUsed(in available), Is.EqualTo(expectedSuccess ? intrinsic.StateReservoir : 0));
        }
    }

    [Test]
    public void CreateAvailableFromIntrinsic_moves_gas_above_the_execution_cap_to_the_reservoir_only_when_capped([Values] bool capExecutionGas)
    {
        EthereumGasPolicy intrinsic = new() { Value = 21_000 };
        ulong gasLimit = Eip7825Constants.DefaultTxGasLimitCap * 2;

        Assert.That(EthereumGasPolicy.TryCreateAvailableFromIntrinsic(gasLimit, in intrinsic, Amsterdam.Instance, out EthereumGasPolicy available, capExecutionGas), Is.True);

        ulong expectedRemaining = capExecutionGas ? Eip7825Constants.DefaultTxGasLimitCap - 21_000 : gasLimit - 21_000;
        Assert.That((EthereumGasPolicy.GetRemainingGas(in available), EthereumGasPolicy.GetStateReservoir(in available)),
            Is.EqualTo((expectedRemaining, (long)(gasLimit - 21_000 - expectedRemaining))));
    }

    [Test]
    public void MinRequiredGasLimit_includes_state_reservoir_unlike_state_blind_minimal_gas()
    {
        EthereumGasPolicy standard = new() { Value = 30_000, StateReservoir = 183_600 };
        EthereumGasPolicy floor = new() { Value = 21_000 };
        IntrinsicGas<EthereumGasPolicy> intrinsic = new(standard, floor);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(intrinsic.StandardGas, Is.EqualTo(213_600UL));
            Assert.That(intrinsic.MinRequiredGasLimit, Is.EqualTo(213_600UL));
            Assert.That(EthereumGasPolicy.GetRemainingGas(intrinsic.MinimalGas), Is.EqualTo(30_000UL));
        }
    }

    [Test]
    public void MinRequiredGasLimit_matches_state_blind_minimal_gas_without_state()
    {
        EthereumGasPolicy standard = new() { Value = 25_000 };
        EthereumGasPolicy floor = new() { Value = 30_000 };
        IntrinsicGas<EthereumGasPolicy> intrinsic = new(standard, floor);

        Assert.That(intrinsic.MinRequiredGasLimit, Is.EqualTo(30_000UL));
        Assert.That(intrinsic.MinRequiredGasLimit, Is.EqualTo(EthereumGasPolicy.GetRemainingGas(intrinsic.MinimalGas)));
    }

    [TestCase(20_000UL, false)]
    [TestCase(30_000UL, false)]
    [TestCase(40_000UL, true)]
    public void MinimalGas_preserves_selected_policy(ulong floorValue, bool selectFloor)
    {
        EthereumGasPolicy standard = new() { Value = 30_000, StateReservoir = 100, StateGasUsed = 200, StateGasSpill = 300, StateGasSpillRefunded = 400 };
        EthereumGasPolicy floor = new() { Value = floorValue, StateReservoir = 500, StateGasUsed = 600, StateGasSpill = 700, StateGasSpillRefunded = 800 };
        IntrinsicGas<EthereumGasPolicy> intrinsic = new(standard, floor);
        EthereumGasPolicy expected = selectFloor ? floor : standard;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(intrinsic.MinimalGas, Is.EqualTo(expected));
            Assert.That((EthereumGasPolicy)intrinsic, Is.EqualTo(expected));
        }
    }

    [TestCase(100UL, 40UL, 10L, 50UL, TestName = "positive_reservoir_is_subtracted")]
    [TestCase(100UL, 40UL, -10L, 70UL, TestName = "negative_reservoir_spill_is_added_back")]
#if !DEBUG
    // In Debug, the invariant guard terminates the test process before the Release fallback can run.
    [TestCase(100UL, 101UL, 0L, 100UL, TestName = "gas_left_above_limit_falls_back_to_gas_limit")]
    [TestCase(ulong.MaxValue, 0UL, -1L, ulong.MaxValue, TestName = "spill_overflowing_ulong_falls_back_to_gas_limit")]
#endif
    public void GetPreRefundGas_handles_signed_reservoir_without_wrapping(
        ulong gasLimit,
        ulong remainingGas,
        long stateReservoir,
        ulong expected)
    {
        EthereumGasPolicy gas = new() { Value = remainingGas, StateReservoir = stateReservoir };

        ulong preRefundGas = GetPreRefundGas(in gas, gasLimit);

        Assert.That(preRefundGas, Is.EqualTo(expected));
    }

    [Test, Combinatorial]
    public void Specialized_sload_base_matches_price_book(
        [Values] bool hotAndCold,
        [Values(0UL, 99UL, 800UL, 10000UL)] ulong availableGas)
    {
        IReleaseSpec spec = CreateAccessSpec(hotAndCold, false);
        EthereumGasPolicy expectedGas = EthereumGasPolicy.FromULong(availableGas);
        EthereumGasPolicy actualGas = expectedGas;
        bool expected = EthereumGasPolicy.UpdateGas(ref expectedGas, spec.GasCosts.SLoadCost);
        spec.ClearReceivedCalls();

        bool actual = hotAndCold
            ? EthereumGasPolicy.TryConsumeSLoadBaseGas<OnFlag>(ref actualGas, spec)
            : EthereumGasPolicy.TryConsumeSLoadBaseGas<OffFlag>(ref actualGas, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            AssertGasMatches(in actualGas, in expectedGas);
            if (hotAndCold) Assert.That(spec.ReceivedCalls(), Is.Empty);
        }
    }

    [Test, Combinatorial]
    public void Specialized_exp_price_matches_price_book(
        [Values] bool eip160,
        [Values(0UL, 1UL, 32UL)] ulong exponentBytes,
        [Values(0UL, 9UL, 10UL, 49UL, 50UL, 1599UL, 1600UL)] ulong availableGas)
    {
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        spec.UseExpDDosProtection.Returns(eip160);
        SpecGasCosts gasCosts = new(spec);
        spec.GasCosts.Returns(gasCosts);
        EthereumGasPolicy expectedGas = EthereumGasPolicy.FromULong(availableGas);
        EthereumGasPolicy actualGas = expectedGas;
        bool expected = EthereumGasPolicy.UpdateGas(ref expectedGas, spec.GasCosts.ExpByteCost * exponentBytes);
        spec.ClearReceivedCalls();

        bool actual = eip160
            ? EthereumGasPolicy.TryConsumeExpBytes<OnFlag>(ref actualGas, spec, exponentBytes)
            : EthereumGasPolicy.TryConsumeExpBytes<OffFlag>(ref actualGas, spec, exponentBytes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            AssertGasMatches(in actualGas, in expectedGas);
            Assert.That(spec.ReceivedCalls(), Is.Empty);
        }
    }

    private static ulong GetPreRefundGas<TGasPolicy>(in TGasPolicy gas, ulong gasLimit)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        => TGasPolicy.GetPreRefundGas(in gas, gasLimit);
}
