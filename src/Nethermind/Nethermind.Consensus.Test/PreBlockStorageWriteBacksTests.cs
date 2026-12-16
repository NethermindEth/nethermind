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
    public void Finds_no_creation_when_no_account_with_storage_starts_at_a_zero_nonce()
    {
        Block block = BuildBlock(withCreation: false);

        Assert.That(Create(block, new GasValidationResultSlot[3], CancellationToken.None), Is.Null);
    }

    [Test]
    public void Moves_the_creation_ahead_and_keeps_the_rest_of_the_order()
    {
        Block block = BuildBlock(withCreation: true);
        using PreBlockStorageWriteBacks writeBacks = Create(block, new GasValidationResultSlot[3], CancellationToken.None);
        int[] order = [2, 0, 1];

        writeBacks.MoveCreationsToFront(order, order.Length);

        Assert.That(order, Is.EqualTo(new[] { 1, 2, 0 }));
    }

    [Test]
    public void A_later_reader_waits_for_the_creation_and_reads_its_write_back()
    {
        Block block = BuildBlock(withCreation: true);
        GasValidationResultSlot[] gasResults = NewSlots();
        using PreBlockStorageWriteBacks writeBacks = Create(block, gasResults, CancellationToken.None);

        Task<UInt256> writtenBack = Task.Run(() => Resolve(writeBacks, WrittenBack));
        Task<UInt256> wiped = Task.Run(() => Resolve(writeBacks, Wiped));
        Assert.That(writtenBack.Wait(TimeSpan.FromMilliseconds(100)), Is.False, "The reader must wait for the creation.");

        writeBacks.Publish(CreationIndex, CreationSlice());
        gasResults[CreationIndex - 1].TrySetResult(new GasValidationResult(0, 0, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(writtenBack.Wait(TimeSpan.FromSeconds(10)) ? writtenBack.Result : default, Is.EqualTo(PreBlockValue));
            Assert.That(wiped.Wait(TimeSpan.FromSeconds(10)) ? wiped.Result : PreBlockValue, Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void A_later_reader_fails_without_hanging_when_the_creation_fails_or_the_block_is_rejected([Values] bool creationFails)
    {
        Block block = BuildBlock(withCreation: true);
        GasValidationResultSlot[] gasResults = NewSlots();
        using CancellationTokenSource rejection = new();
        using PreBlockStorageWriteBacks writeBacks = Create(block, gasResults, rejection.Token);

        Task<UInt256> reader = Task.Run(() => Resolve(writeBacks, WrittenBack));
        if (creationFails) gasResults[CreationIndex - 1].TrySetResult(new GasValidationResult(0, 0, new InvalidBlockException(block, "creation failed")));
        else rejection.CancelAfter(TimeSpan.FromMilliseconds(50));

        using CancellationTokenSource timeout = new();
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        Assert.That(() => reader.Wait(timeout.Token), Throws.InstanceOf<AggregateException>().With.InnerException.InstanceOf<InvalidBlockException>());
    }

    private static PreBlockStorageWriteBacks Create(Block block, GasValidationResultSlot[] gasResults, CancellationToken rejection)
    {
        IWorldState parent = Substitute.For<IWorldState>();
        parent.TryGetAccount(Created, out Arg.Any<AccountStruct>()).Returns(call =>
        {
            call[1] = new AccountStruct(0, 0, Keccak.Zero.ValueHash256, Keccak.OfAnEmptyString.ValueHash256);
            return true;
        });
        parent.TryGetAccount(Factory, out Arg.Any<AccountStruct>()).Returns(call =>
        {
            call[1] = new AccountStruct(1, 0, Keccak.Zero.ValueHash256, Keccak.Zero.ValueHash256);
            return true;
        });

        return PreBlockStorageWriteBacks.TryCreate(block, parent, gasResults, new object(), static _ => null, CancellationToken.None, rejection);
    }

    private static Block BuildBlock(bool withCreation)
    {
        ReadOnlyAccountChanges factory = new(Factory, [], [WrittenBack], [], [new NonceChange(1, 2)], []);
        ReadOnlyAccountChanges created = new(Created, [], [Wiped, WrittenBack], [], [new NonceChange(CreationIndex, 1)], []);
        Block block = Build.A.Block.WithTransactions(Build.A.Transaction.TestObject, Build.A.Transaction.TestObject, Build.A.Transaction.TestObject).TestObject;
        block.BlockAccessList = new ReadOnlyBlockAccessList(withCreation ? [created, factory] : [factory], withCreation ? 2 : 1);
        return block;
    }

    private static GasValidationResultSlot[] NewSlots() => [new(), new(), new()];

    /// <summary>A creation slice that writes one slot back to its pre-block value.</summary>
    private static BlockAccessListAtIndex CreationSlice()
    {
        BlockAccessListAtIndex slice = new() { Index = CreationIndex };
        slice.RecordPreBlockStorageWipe(Created, PreBlockStorageWipe.Created);
        slice.RecordReadAndGet(Created).SeedPreTxStorage(in WrittenBack, in PreBlockValue);
        slice.AddStorageChange(Created, in WrittenBack, UInt256.Zero, 7);
        slice.AddStorageChange(Created, in WrittenBack, 7, PreBlockValue);
        return slice;
    }

    private static UInt256 Resolve(PreBlockStorageWriteBacks writeBacks, UInt256 slot)
    {
        UInt256 value = default;
        writeBacks.Resolve(new StorageCell(Created, slot), CreationIndex + 1, ref value);
        return value;
    }
}
