// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.State.Flat;
using NUnit.Framework;

using Nethermind.Int256;

using System;

namespace Nethermind.Store.Test;

[TestFixture]
public class FlatSameBlockDestroyTests
{
    private static readonly Address Contract = TestItem.AddressA;

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void Storage_of_a_contract_destroyed_in_its_creation_block_is_gone_before_and_after_persistence(bool recreatedInSameBlock, bool markDestroyed)
    {
        (IWorldState worldState, IStateReader reader, IContainer container) = TestWorldStateFactory.CreateFlatForTestWithStateReader();
        using IContainer _ = container;
        Address contract = TestItem.AddressA;
        StorageCell slot = new(contract, 0);
        BlockHeader header;
        using (worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(contract, 1);
            worldState.Set(slot, new UInt256((ReadOnlySpan<byte>)[0x01], isBigEndian: true));
            worldState.Set(new StorageCell(contract, 1), new UInt256((ReadOnlySpan<byte>)[0x02], isBigEndian: true));
            worldState.Commit(Frontier.Instance);

            worldState.GetBalance(contract);
            if (markDestroyed) worldState.MarkStorageDestroyed(contract);
            else worldState.ClearStorage(contract);
            worldState.DeleteAccount(contract);
            worldState.Commit(Frontier.Instance);

            if (recreatedInSameBlock)
            {
                worldState.CreateAccount(contract, 0);
                worldState.Commit(Frontier.Instance);
            }

            worldState.CommitTree(0);
            header = Build.A.BlockHeader.WithNumber(0).WithStateRoot(worldState.StateRoot).TestObject;
        }

        reader.GetStorage(header, contract, 0, out UInt256 beforeFlush);
        container.Resolve<IFlatDbManager>().FlushCache(CancellationToken.None);
        reader.GetStorage(header, contract, 0, out UInt256 afterFlush);
        reader.GetStorage(header, contract, 1, out UInt256 afterFlushSlot1);
        bool accountExists = reader.TryGetAccount(header, contract, out AccountStruct account);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeFlush.IsZero, Is.True, "read through the snapshot bundle");
            Assert.That(afterFlush.IsZero, Is.True, "read from the persisted flat column: a contract destroyed in the block it was created in ends the block with no storage");
            Assert.That(afterFlushSlot1.IsZero, Is.True);
            Assert.That(accountExists, Is.EqualTo(recreatedInSameBlock), "the persisted state is the block's, not an empty one: the re-created account is there and the destroyed one is not");
            if (recreatedInSameBlock) Assert.That(account.Nonce, Is.Zero);
        }
    }

    [Test]
    public void Storage_of_a_removed_contract_stays_cleared_when_a_later_transaction_funds_the_address([Values] bool markDestroyed, [Values] bool recreatedBeforeRemoval)
    {
        (IWorldState worldState, IStateReader reader, IContainer container) = TestWorldStateFactory.CreateFlatForTestWithStateReader();
        using IContainer _ = container;
        BlockHeader header = RemoveAndFundInOneBlock(worldState, markDestroyed, recreatedBeforeRemoval);

        reader.GetStorage(header, Contract, 1, out UInt256 beforeFlush);
        container.Resolve<IFlatDbManager>().FlushCache(CancellationToken.None);
        reader.GetStorage(header, Contract, 1, out UInt256 afterFlush);
        bool accountExists = reader.TryGetAccount(header, Contract, out AccountStruct account);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeFlush, Is.EqualTo(UInt256.Zero));
            Assert.That(afterFlush, Is.EqualTo(UInt256.Zero));
            Assert.That(accountExists, Is.True);
            Assert.That(account.HasStorage, Is.False);
        }
    }

    [Test]
    public void Trie_state_root_of_a_removed_and_funded_contract_matches_the_flat_state_root([Values] bool recreatedBeforeRemoval)
    {
        (IWorldState flatWorldState, _, IContainer container) = TestWorldStateFactory.CreateFlatForTestWithStateReader();
        using IContainer flatContainer = container;
        BlockHeader flatHeader = RemoveAndFundInOneBlock(flatWorldState, markDestroyed: true, recreatedBeforeRemoval);

        IWorldState trieWorldState = TestWorldStateFactory.CreateForTest();
        BlockHeader trieHeader = RemoveAndFundInOneBlock(trieWorldState, markDestroyed: false, recreatedBeforeRemoval);
        using IDisposable trieScope = trieWorldState.BeginScope(trieHeader);
        trieWorldState.Get(new StorageCell(Contract, 1), out UInt256 trieValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(trieHeader.StateRoot, Is.EqualTo(flatHeader.StateRoot));
            Assert.That(trieValue, Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void Storage_of_a_cleared_empty_account_stays_cleared_when_a_later_transaction_funds_the_address([Values] bool funded)
    {
        (IWorldState worldState, IStateReader reader, IContainer container) = TestWorldStateFactory.CreateFlatForTestWithStateReader();
        using IContainer _ = container;
        BlockHeader header = ClearEmptyAndFundInOneBlock(worldState, funded);

        reader.GetStorage(header, Contract, 1, out UInt256 beforeFlush);
        container.Resolve<IFlatDbManager>().FlushCache(CancellationToken.None);
        reader.GetStorage(header, Contract, 1, out UInt256 afterFlush);
        bool accountExists = reader.TryGetAccount(header, Contract, out AccountStruct account);

        IWorldState trieWorldState = TestWorldStateFactory.CreateForTest();
        BlockHeader trieHeader = ClearEmptyAndFundInOneBlock(trieWorldState, funded);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(beforeFlush, Is.EqualTo(UInt256.Zero));
            Assert.That(afterFlush, Is.EqualTo(UInt256.Zero));
            Assert.That(accountExists, Is.EqualTo(funded));
            if (funded) Assert.That(account.HasStorage, Is.False);
            Assert.That(header.StateRoot, Is.EqualTo(trieHeader.StateRoot));
        }
    }

    private static BlockHeader ClearEmptyAndFundInOneBlock(IWorldState worldState, bool funded)
    {
        BlockHeader parent;
        using (worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(Contract, 0);
            worldState.Set(new StorageCell(Contract, 1), (UInt256)7);
            worldState.Commit(Frontier.Instance);
            worldState.CommitTree(1);
            parent = Build.A.BlockHeader.WithNumber(1).WithStateRoot(worldState.StateRoot).TestObject;
        }

        using (worldState.BeginScope(parent))
        {
            worldState.AddToBalance(Contract, UInt256.Zero, London.Instance);
            worldState.Commit(London.Instance, commitRoots: false);

            if (funded)
            {
                worldState.AddToBalanceAndCreateIfNotExists(Contract, UInt256.One, London.Instance);
                worldState.Commit(London.Instance, commitRoots: false);
            }

            worldState.Commit(London.Instance);
            worldState.CommitTree(2);
            return Build.A.BlockHeader.WithNumber(2).WithStateRoot(worldState.StateRoot).TestObject;
        }
    }

    private static BlockHeader RemoveAndFundInOneBlock(IWorldState worldState, bool markDestroyed, bool recreatedBeforeRemoval)
    {
        StorageCell slot = new(Contract, 1);
        BlockHeader parent;
        using (worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(Contract, 0, 1);
            worldState.Set(slot, (UInt256)7);
            worldState.Commit(London.Instance);
            worldState.CommitTree(1);
            parent = Build.A.BlockHeader.WithNumber(1).WithStateRoot(worldState.StateRoot).TestObject;
        }

        using (worldState.BeginScope(parent))
        {
            worldState.Get(slot, out UInt256 _);
            if (recreatedBeforeRemoval)
            {
                worldState.MarkStorageDestroyed(Contract);
                worldState.DeleteAccount(Contract);
                worldState.Commit(London.Instance, commitRoots: false);

                worldState.CreateAccount(Contract, 0, 1);
                worldState.Set(slot, (UInt256)9);
            }

            if (markDestroyed) worldState.MarkStorageDestroyed(Contract);
            else worldState.ClearStorage(Contract);
            worldState.DeleteAccount(Contract);
            worldState.Commit(London.Instance, commitRoots: false);

            worldState.CreateAccount(Contract, 1);
            worldState.Commit(London.Instance, commitRoots: false);

            worldState.Commit(London.Instance);
            worldState.CommitTree(2);
            return Build.A.BlockHeader.WithNumber(2).WithStateRoot(worldState.StateRoot).TestObject;
        }
    }
}
