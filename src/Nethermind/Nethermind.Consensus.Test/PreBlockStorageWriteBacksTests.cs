// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test;

public class PreBlockStorageWriteBacksTests
{
    private const uint CreationIndex = 2;
    private static readonly Address Created = TestItem.AddressA;
    private static readonly Address Factory = TestItem.AddressB;
    private static readonly UInt256 WrittenBack = 2;
    private static readonly UInt256 Wiped = 1;
    private static readonly UInt256 PreBlockValue = 0x16;

    [Test]
    public void Finds_no_creation_without_an_account_that_holds_storage_with_a_zero_nonce_and_no_code([Values] bool createdHasCode)
    {
        Block block = BuildBlock(withCreation: createdHasCode);

        Assert.That(Create(block, new GasValidationResultSlot[3], createdHasCode: createdHasCode), Is.Null);
    }

    [Test]
    public void Moves_the_creation_and_each_earlier_transaction_that_can_create_ahead_and_keeps_the_rest_of_the_order([Values] bool earlierCreates)
    {
        Block block = BuildBlock(withCreation: true, earlierCreates);
        int[] order = [2, 0, 1];

        using PreBlockStorageWriteBacks writeBacks = Create(block, new GasValidationResultSlot[3], order: order);

        Assert.That(order, Is.EqualTo(earlierCreates ? new[] { 0, 1, 2 } : new[] { 1, 2, 0 }));
    }

    [Test]
    public void The_candidate_waits_for_an_earlier_creation_and_reads_a_slot_it_destroyed_as_zero([Values] bool destroyed)
    {
        Block block = BuildBlock(withCreation: true, earlierCreates: true);
        GasValidationResultSlot[] gasResults = NewSlots();
        using PreBlockStorageWriteBacks writeBacks = Create(block, gasResults);

        Task<(bool, UInt256)> reader = Task.Run(() => Resolve(writeBacks, WrittenBack, CreationIndex));
        Assert.That(reader.Wait(TimeSpan.FromMilliseconds(100)), Is.False, "The candidate must wait for the earlier creation.");

        BlockAccessListAtIndex earlier = new() { Index = CreationIndex - 1 };
        if (destroyed) earlier.RecordPreBlockStorageWipe(Created, PreBlockStorageWipe.Created);
        writeBacks.Publish(CreationIndex - 1, earlier);
        gasResults[CreationIndex - 2].TrySetResult(new GasValidationResult(0, 0, null));

        Assert.That(reader.Wait(TimeSpan.FromSeconds(10)) ? reader.Result : (!destroyed, PreBlockValue), Is.EqualTo((destroyed, UInt256.Zero)));
    }

    [Test]
    public void A_later_reader_waits_for_the_candidate_and_reads_what_it_published([Values] bool wiped)
    {
        Block block = BuildBlock(withCreation: true);
        GasValidationResultSlot[] gasResults = NewSlots();
        using PreBlockStorageWriteBacks writeBacks = Create(block, gasResults);

        Task<(bool, UInt256)> writtenBack = Task.Run(() => Resolve(writeBacks, WrittenBack));
        Task<(bool, UInt256)> wipedSlot = Task.Run(() => Resolve(writeBacks, Wiped));
        Assert.That(writtenBack.Wait(TimeSpan.FromMilliseconds(100)), Is.False, "The reader must wait for the candidate.");

        writeBacks.Publish(CreationIndex, CreationSlice(wiped));
        gasResults[CreationIndex - 1].TrySetResult(new GasValidationResult(0, 0, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(writtenBack.Wait(TimeSpan.FromSeconds(10)) ? writtenBack.Result : default, Is.EqualTo((wiped, wiped ? PreBlockValue : UInt256.Zero)));
            Assert.That(wipedSlot.Wait(TimeSpan.FromSeconds(10)) ? wipedSlot.Result : (!wiped, PreBlockValue), Is.EqualTo((wiped, UInt256.Zero)));
        }
    }

    [Test]
    public void An_empty_candidate_waits_for_every_earlier_transaction_and_sees_its_touch_removal([Values] bool removed)
    {
        Block block = BuildBlock(withCreation: true);
        GasValidationResultSlot[] gasResults = NewSlots();
        int[] order = [2, 0, 1];
        using PreBlockStorageWriteBacks writeBacks = Create(block, gasResults, order: order, createdBalance: 0);

        Task<(bool, UInt256)> candidate = Task.Run(() => Resolve(writeBacks, WrittenBack, CreationIndex));
        Assert.That(candidate.Wait(TimeSpan.FromMilliseconds(100)), Is.False, "The candidate must wait for the earlier transaction.");

        BlockAccessListAtIndex earlier = new() { Index = CreationIndex - 1 };
        earlier.RecordPreBlockStorageWipe(Created, PreBlockStorageWipe.Touched);
        if (!removed) earlier.AddBalanceChange(Created, UInt256.Zero, UInt256.One);
        writeBacks.Publish(CreationIndex - 1, earlier);
        gasResults[CreationIndex - 2].TrySetResult(new GasValidationResult(0, 0, null));
        writeBacks.Publish(CreationIndex, new BlockAccessListAtIndex { Index = CreationIndex });
        gasResults[CreationIndex - 1].TrySetResult(new GasValidationResult(0, 0, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(order, Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(candidate.Wait(TimeSpan.FromSeconds(10)) ? candidate.Result : (!removed, PreBlockValue), Is.EqualTo((removed, UInt256.Zero)));
            Assert.That(writeBacks.IsRemovedBefore(Created, CreationIndex), Is.EqualTo(removed));
            Assert.That(Resolve(writeBacks, Wiped), Is.EqualTo((removed, UInt256.Zero)));
        }
    }

    public enum CreationOutcome { Fails, Crashes, BlockRejected, ProcessingCancelled }

    [Test]
    public void A_later_reader_fails_without_hanging_when_the_creation_does_not_complete([Values] CreationOutcome outcome)
    {
        Block block = BuildBlock(withCreation: true);
        GasValidationResultSlot[] gasResults = NewSlots();
        using CancellationTokenSource rejection = new();
        using CancellationTokenSource cancellation = new();
        using PreBlockStorageWriteBacks writeBacks = Create(block, gasResults, rejection: rejection.Token, cancellation: cancellation.Token);

        Task<(bool, UInt256)> reader = Task.Run(() => Resolve(writeBacks, WrittenBack));
        GasValidationResultSlot creation = gasResults[CreationIndex - 1];
        Action complete = outcome switch
        {
            CreationOutcome.Fails => () => creation.TrySetResult(new GasValidationResult(0, 0, new InvalidBlockException(block, "creation failed"))),
            CreationOutcome.Crashes => () => creation.TrySetCanceled(),
            CreationOutcome.BlockRejected => () => rejection.CancelAfter(TimeSpan.FromMilliseconds(50)),
            _ => () => cancellation.CancelAfter(TimeSpan.FromMilliseconds(50)),
        };
        complete();

        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        Type expected = outcome == CreationOutcome.ProcessingCancelled ? typeof(OperationCanceledException) : typeof(InvalidBlockException);
        Assert.That(() => reader.Wait(timeout.Token), Throws.InstanceOf<AggregateException>().With.InnerException.TypeOf(expected));
    }

    private static PreBlockStorageWriteBacks Create(Block block, GasValidationResultSlot[] gasResults, int[]? order = null,
        bool createdHasCode = false, CancellationToken rejection = default, CancellationToken cancellation = default, ulong createdBalance = 1)
    {
        IWorldState parent = Substitute.For<IWorldState>();
        parent.TryGetAccount(Created, out Arg.Any<AccountStruct>()).Returns(call =>
        {
            call[1] = new AccountStruct(0, createdBalance, Keccak.Zero.ValueHash256, createdHasCode ? Keccak.Zero.ValueHash256 : Keccak.OfAnEmptyString.ValueHash256);
            return true;
        });
        parent.TryGetAccount(Factory, out Arg.Any<AccountStruct>()).Returns(call =>
        {
            call[1] = new AccountStruct(1, 0, Keccak.Zero.ValueHash256, Keccak.Zero.ValueHash256);
            return true;
        });

        return PreBlockStorageWriteBacks.TryCreate(block, parent, order ?? [0, 1, 2], gasResults, new object(), static _ => null, cancellation, rejection)!;
    }

    /// <param name="earlierCreates">Whether the factory creates before the candidate, at index 1, rather than after it.</param>
    private static Block BuildBlock(bool withCreation, bool earlierCreates = false)
    {
        ReadOnlyAccountChanges factory = new(Factory, [], [WrittenBack], [], [new NonceChange(earlierCreates ? 1u : 3u, 2)], []);
        ReadOnlyAccountChanges created = new(Created, [], [Wiped, WrittenBack], [], [new NonceChange(CreationIndex, 1)], []);
        Block block = Build.A.Block.WithTransactions(Build.A.Transaction.TestObject, Build.A.Transaction.TestObject, Build.A.Transaction.TestObject).TestObject;
        block.BlockAccessList = new ReadOnlyBlockAccessList(withCreation ? [created, factory] : [factory], withCreation ? 2 : 1);
        return block;
    }

    private static GasValidationResultSlot[] NewSlots() => [new(), new(), new()];

    /// <summary>A candidate slice that changes the nonce and writes one slot back to its pre-block value, after a creation wipe if <paramref name="wiped"/>.</summary>
    private static BlockAccessListAtIndex CreationSlice(bool wiped)
    {
        BlockAccessListAtIndex slice = new() { Index = CreationIndex };
        if (wiped) slice.RecordPreBlockStorageWipe(Created, PreBlockStorageWipe.Created);
        slice.AddNonceChange(Created, 0, 1);
        slice.RecordReadAndGet(Created).SeedPreTxStorage(in WrittenBack, in PreBlockValue);
        slice.AddStorageChange(Created, in WrittenBack, UInt256.Zero, 7);
        slice.AddStorageChange(Created, in WrittenBack, 7, PreBlockValue);
        return slice;
    }

    private static (bool Wiped, UInt256 Value) Resolve(PreBlockStorageWriteBacks writeBacks, UInt256 slot, uint readerIndex = CreationIndex + 1)
    {
        bool wiped = writeBacks.TryResolve(new StorageCell(Created, slot), readerIndex, out UInt256 value);
        return (wiped, value);
    }
}
