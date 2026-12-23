// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Reflection;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Buffers;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Db;
using Nethermind.Db;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Int256;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Logging;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing.State;
using Nethermind.State;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Store.Test;

[TestFixture(false)]
[TestFixture(true)]
[Parallelizable(ParallelScope.All)]
public class StateProviderTests(bool useFlat)
{
    private static readonly Hash256 Hash1 = Keccak.Compute("1");
    private static readonly Hash256 Hash2 = Keccak.Compute("2");
    private readonly Address _address1 = new(Hash1);
    private static readonly ILogManager Logger = LimboLogs.Instance;

    private class Context : IDisposable
    {
        public IWorldState WorldState { get; }
        private readonly IContainer? _container;

        public Context(bool useFlat, IStateHeaderProvider stateHeaderProvider, ILogManager? logManager = null)
        {
            logManager ??= Logger;
            if (useFlat)
            {
                (IWorldStateScopeProvider scopeProvider, IContainer container) = TestWorldStateFactory.CreateFlatScopeProvider(stateHeaderProvider);
                _container = container;
                WorldState = new WorldState(scopeProvider, logManager);
            }
            else
            {
                WorldState = TestWorldStateFactory.CreateForTest(logManager: logManager);
            }
        }

        public void Dispose() => _container?.Dispose();
    }

    [Test]
    public void ApplyBal_MatchesTheSameChangesMadeThroughTheWorldState([Values(1, 32)] int extraStorageSlots)
    {
        byte[] code = Bytes.FromHexString("0x60006000");
        // EIP-8298: AddressE adopts by hash the code AddressF deposits and later replaces, so only F's first change has it.
        byte[] adoptedCode = Bytes.FromHexString("0x60016001");
        byte[] replacementCode = Bytes.FromHexString("0x60026002");
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressA)
                    .WithBalanceChanges(new BalanceChange(1, 120), new BalanceChange(2, 150))
                    .WithNonceChanges(new NonceChange(1, 3))
                    .WithStorageChanges(1, new StorageChange(1, 0x2A))
                    .WithStorageChanges(2, new StorageChange(1, 0))
                    .TestObject,
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressB)
                    .WithBalanceChanges(new BalanceChange(1, 0))
                    .TestObject,
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressC)
                    .WithNonceChanges(new NonceChange(1, 1))
                    .WithCodeChanges(new CodeChange(1, code))
                    .WithStorageChanges(5, new StorageChange(1, 7))
                    .TestObject,
                // Storage-only, like the beacon-root and history system contracts in every block.
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressD)
                    .WithStorageChanges(1, new StorageChange(1, 0x55))
                    .TestObject,
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressE)
                    .WithCodeChanges(CodeChange.Adopted(2, ValueKeccak.Compute(adoptedCode)))
                    .TestObject,
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressF)
                    .WithCodeChanges(new CodeChange(1, adoptedCode), new CodeChange(3, replacementCode))
                    .TestObject)
            .TestObject;

        ReadOnlyAccountChanges[] expanded = new ReadOnlyAccountChanges[bal.AccountChanges.Count];
        int accountIndex = 0;
        foreach (ReadOnlyAccountChanges account in bal.AccountChanges)
        {
            if (account.Address != TestItem.AddressA && account.Address != TestItem.AddressC && account.Address != TestItem.AddressD)
            {
                expanded[accountIndex++] = account;
                continue;
            }
            ReadOnlySlotChanges[] slots = new ReadOnlySlotChanges[account.StorageChanges.Length + extraStorageSlots];
            account.StorageChanges.CopyTo(slots, 0);
            for (int i = 0; i < extraStorageSlots; i++)
                slots[account.StorageChanges.Length + i] = new ReadOnlySlotChanges((UInt256)(10 + i), [new StorageChange(1, (UInt256)(i + 1))]);
            expanded[accountIndex++] = new ReadOnlyAccountChanges(account.Address, slots, account.StorageReads, account.BalanceChanges, account.NonceChanges, account.CodeChanges);
        }
        bal = Build.A.BlockAccessList.WithAccountChanges(expanded).TestObject;

        using Context executed = new(useFlat, UnavailableStateHeaderProvider.Instance);
        Hash256 executedRoot = CommitBlockOverGenesis(executed.WorldState, state =>
        {
            state.AddToBalance(TestItem.AddressA, 50, Amsterdam.Instance);
            state.SetNonce(TestItem.AddressA, 3);
            state.Set(new StorageCell(TestItem.AddressA, 1), 0x2A);
            state.Set(new StorageCell(TestItem.AddressA, 2), 0);
            state.SubtractFromBalance(TestItem.AddressB, 5, Amsterdam.Instance);
            state.CreateAccount(TestItem.AddressC, 0, 1);
            state.InsertCode(TestItem.AddressC, code, Amsterdam.Instance);
            state.Set(new StorageCell(TestItem.AddressC, 5), 7);
            state.Set(new StorageCell(TestItem.AddressD, 1), 0x55);
            foreach (Address address in new[] { TestItem.AddressA, TestItem.AddressC, TestItem.AddressD })
                for (int i = 0; i < extraStorageSlots; i++)
                    state.Set(new StorageCell(address, (UInt256)(10 + i)), (UInt256)(i + 1));
            state.CreateAccount(TestItem.AddressF, 0);
            state.InsertCode(TestItem.AddressF, adoptedCode, Amsterdam.Instance);
            state.CreateAccount(TestItem.AddressE, 0);
            state.InsertCode(TestItem.AddressE, adoptedCode, Amsterdam.Instance);
            state.InsertCode(TestItem.AddressF, replacementCode, Amsterdam.Instance);
        }, readBack: static _ => { });

        using Context applied = new(useFlat, UnavailableStateHeaderProvider.Instance);
        Hash256 appliedRoot = CommitBlockOverGenesis(applied.WorldState, state =>
        {
            state.ApplyBal(bal);
            state.RecalculateStateRoot();
        }, readBack: state =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(state.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)150));
                Assert.That(state.GetNonce(TestItem.AddressA), Is.EqualTo(3ul));
                state.Get(new StorageCell(TestItem.AddressA, 1), out UInt256 changedSlot);
                Assert.That(changedSlot, Is.EqualTo((UInt256)0x2A));
                state.Get(new StorageCell(TestItem.AddressA, 2), out UInt256 zeroedSlot);
                Assert.That(zeroedSlot, Is.EqualTo(UInt256.Zero));
                state.Get(new StorageCell(TestItem.AddressA, 3), out UInt256 untouchedSlot);
                Assert.That(untouchedSlot, Is.EqualTo((UInt256)0x33));
                Assert.That(state.AccountExists(TestItem.AddressB), Is.False, "an account left empty is removed under EIP-158");
                Assert.That(state.GetCode(TestItem.AddressC), Is.SequenceEqualTo(code));
                state.Get(new StorageCell(TestItem.AddressC, 5), out UInt256 newSlot);
                Assert.That(newSlot, Is.EqualTo((UInt256)7));
                state.Get(new StorageCell(TestItem.AddressD, 1), out UInt256 storageOnlySlot);
                Assert.That(storageOnlySlot, Is.EqualTo((UInt256)0x55));
                Assert.That(state.GetCode(TestItem.AddressE), Is.SequenceEqualTo(adoptedCode), "adopted code");
                Assert.That(state.GetCode(TestItem.AddressF), Is.SequenceEqualTo(replacementCode), "replaced code");
            }
        });

        Assert.That(appliedRoot, Is.EqualTo(executedRoot));

        static Hash256 CommitBlockOverGenesis(IWorldState state, Action<IWorldState> changeBlock, Action<IWorldState> readBack)
        {
            using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
            state.CreateAccount(TestItem.AddressA, 100, 1);
            state.Set(new StorageCell(TestItem.AddressA, 1), 0x11);
            state.Set(new StorageCell(TestItem.AddressA, 2), 0x22);
            state.Set(new StorageCell(TestItem.AddressA, 3), 0x33);
            state.CreateAccount(TestItem.AddressB, 5);
            state.CreateAccount(TestItem.AddressD, 1);
            state.Set(new StorageCell(TestItem.AddressD, 1), 0x44);
            state.Commit(Amsterdam.Instance, isGenesis: true);
            state.CommitTree(0);

            changeBlock(state);
            state.Commit(Amsterdam.Instance);
            state.CommitTree(1);
            readBack(state);
            return state.StateRoot;
        }
    }

    [Test]
    public void ApplyAccountOverlay_AfterBlockStartCommit_PreservesUnchangedFields()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState state = ctx.WorldState;
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        state.CreateAccount(_address1, 7, 3);
        state.Commit(Frontier.Instance);

        Assert.That(state.TryApplyAccountOverlay(new BalanceOverlay(_address1)), Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.GetBalance(_address1), Is.EqualTo((UInt256)99), "the prefix replaces the cached balance");
            Assert.That(state.GetNonce(_address1), Is.EqualTo(3), "the block-start nonce is not flushed to the scope and must survive");
        }
    }

    [Test]
    public void ApplyAccountOverlay_WhenMissingAccountWasCached_UsesCreatedAccount()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState state = ctx.WorldState;
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        state.WarmUp(_address1);
        Assert.That(state.GetBalance(_address1), Is.EqualTo(UInt256.Zero));
        state.Commit(Frontier.Instance);

#pragma warning disable NUnit2045 // Keep this state-changing operation separate from its prerequisites, dependent observations, or subsequent mutations.
        Assert.That(state.TryApplyAccountOverlay(new BalanceOverlay(_address1)), Is.True);
#pragma warning restore NUnit2045

        Assert.That(state.GetBalance(_address1), Is.EqualTo((UInt256)99), "cached misses must not hide the prefix-created account");
    }

    [Test]
    public void ApplyAccountOverlay_WhenBlockStartStorageOverlaps_RefusesWithoutChangingAccounts([Values] bool write)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState state = ctx.WorldState;
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        state.CreateAccount(_address1, 7, 3);
        StorageCell cell = new(_address1, UInt256.One);
        state.Get(cell, out _);
        if (write) state.Set(cell, (UInt256)42);
        state.Commit(Frontier.Instance);

        Assert.That(state.TryApplyAccountOverlay(new BalanceOverlay(_address1, hasStorage: true)), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.GetBalance(_address1), Is.EqualTo((UInt256)7));
            state.Get(cell, out UInt256 value);
            Assert.That(value, Is.EqualTo(write ? (UInt256)42 : UInt256.Zero));
        }
    }

    [Test]
    public void DeleteAccount_WhenTheBlockNeverReadTheAccount_RecordsTheRemovalWithItsStorage()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        WorldState state = (WorldState)ctx.WorldState;
        BlockHeader baseBlock;
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.CreateAccount(_address1, 1);
            state.Set(new StorageCell(_address1, 1), 5);
            state.Commit(Frontier.Instance);
            state.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(state.StateRoot).TestObject;
        }

        using IDisposable scope = state.BeginScope(baseBlock);
        state.DeleteAccount(_address1);
        state.Commit(Frontier.Instance);

        List<AddressAsKey> removed = state._stateProvider.DetachRemovedAccountsWithStorage();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.AccountExists(_address1), Is.False, "the delete must land without the block having read the account first");
            Assert.That(removed, Is.EqualTo(new[] { (AddressAsKey)_address1 }), "a storage cache learns of the wipe only through the recorded removal");
        }
        state._stateProvider.ReturnRemovedAccounts(removed);
    }

    [Test]
    public void DeleteAccount_WhenRecreatedAndDeletedAgainInOneCommit_RemovesThePreExistingAccount([Values] bool createdOverInFirstTx)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        WorldState state = (WorldState)ctx.WorldState;
        BlockHeader baseBlock;
        using (state.BeginScope(IWorldState.PreGenesis))
        {
            state.CreateAccount(_address1, 1);
            state.Set(new StorageCell(_address1, 1), 5);
            state.Commit(Frontier.Instance);
            state.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(state.StateRoot).TestObject;
        }

        using IDisposable scope = state.BeginScope(baseBlock);
        // Block production commits once per block, so both self-destructs share one journal.
        state.GetBalance(_address1);
        // A CREATE2 onto the pre-funded address updates it rather than creating it.
        if (createdOverInFirstTx) state.IncrementNonce(_address1);
        state.ClearStorage(_address1);
        state.DeleteAccount(_address1);
        state.CreateAccount(_address1, 0);
        state.ClearStorage(_address1);
        state.DeleteAccount(_address1);
        state.Commit(Cancun.Instance);
        state.RecalculateStateRoot();

        List<AddressAsKey> removed = state._stateProvider.DetachRemovedAccountsWithStorage();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.AccountExists(_address1), Is.False);
            Assert.That(state.StateRoot, Is.EqualTo(Keccak.EmptyTreeHash));
            Assert.That(removed, Is.EqualTo(new[] { (AddressAsKey)_address1 }));
        }
        state._stateProvider.ReturnRemovedAccounts(removed);
    }

    [Test]
    public void Eip_158_zero_value_transfer_deletes()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState frontierProvider = ctx.WorldState;
        BlockHeader baseBlock;
        using (IDisposable _ = frontierProvider.BeginScope(IWorldState.PreGenesis))
        {
            frontierProvider.CreateAccount(_address1, 0);
            frontierProvider.Commit(Frontier.Instance);
            frontierProvider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(frontierProvider.StateRoot).TestObject;
        }

        IWorldState provider = frontierProvider;
        using (IDisposable _ = provider.BeginScope(baseBlock))
        {
            provider.AddToBalance(_address1, 0, SpuriousDragon.Instance);
            provider.Commit(SpuriousDragon.Instance);
            Assert.That(provider.AccountExists(_address1), Is.False);
        }
    }

    [Test]
    public void RemoveEmptyAccounts_RemovesAccountsLeftEmptyAfterTheSnapshot_AndRestoreUndoesIt()
    {
        Address drained = _address1;
        Address untouchedEmpty = TestItem.AddressB;
        Address touchedThenFunded = TestItem.AddressC;
        Address emptyBeforeSnapshot = TestItem.AddressD;
        StorageCell drainedSlot = new(drained, 1);
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(drained, 1);
            provider.Set(drainedSlot, 7);
            provider.CreateAccount(untouchedEmpty, 0);
            provider.CreateAccount(touchedThenFunded, 0);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using IDisposable scope = provider.BeginScope(baseBlock);
        provider.CreateAccount(emptyBeforeSnapshot, 0);
        Snapshot snapshot = provider.TakeSnapshot(newTransactionStart: true);
        provider.SubtractFromBalance(drained, 1, SpuriousDragon.Instance);
        provider.AddToBalance(touchedThenFunded, 0, SpuriousDragon.Instance);
        provider.AddToBalance(touchedThenFunded, 1, SpuriousDragon.Instance);
        provider.GetBalance(untouchedEmpty);

        provider.RemoveEmptyAccounts(in snapshot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.AccountExists(drained), Is.False);
            Assert.That(provider.AccountExists(untouchedEmpty), Is.True, "only a change after the snapshot removes an account");
            Assert.That(provider.AccountExists(touchedThenFunded), Is.True, "only the newest change decides");
            Assert.That(provider.AccountExists(emptyBeforeSnapshot), Is.True, "a change before the snapshot does not remove an account");
        }

        provider.CreateAccount(drained, 1);
        provider.Get(drainedSlot, out UInt256 slotAfterRecreate);
        Assert.That(slotAfterRecreate, Is.EqualTo(UInt256.Zero), "the storage goes with the removed account");

        provider.Restore(snapshot);

        provider.Get(drainedSlot, out UInt256 slotAfterRestore);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetBalance(drained), Is.EqualTo(UInt256.One), "block production rolls a transaction back through its snapshot");
            Assert.That(slotAfterRestore, Is.EqualTo((UInt256)7));
        }
    }

    [Test]
    public void Cold_account_read_tracks_writes_and_rollback([Values] bool exists)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        BlockHeader baseBlock;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            if (exists) provider.CreateAccount(_address1, 1);
            provider.Commit(Frontier.Instance);
            provider.CommitTree(0);
            baseBlock = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using IDisposable scope = provider.BeginScope(baseBlock);
        Assert.That(provider.AccountExists(_address1), Is.EqualTo(exists));
        Snapshot snapshot = provider.TakeSnapshot();
        if (exists) provider.AddToBalance(_address1, 2, Frontier.Instance);
        else provider.CreateAccount(_address1, 3);
        Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)3));

        provider.Restore(snapshot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.AccountExists(_address1), Is.EqualTo(exists));
            Assert.That(provider.GetBalance(_address1), Is.EqualTo(exists ? UInt256.One : UInt256.Zero));
        }
    }

    [Test]
    public void Eip_158_touch_zero_value_system_account_is_not_deleted()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        Address systemUser = Address.SystemUser;

        provider.CreateAccount(systemUser, 0);
        provider.Commit(Homestead.Instance);

        ReleaseSpec releaseSpec = new() { IsEip158Enabled = true, Eip158IgnoredAccount = systemUser };
        provider.InsertCode(systemUser, System.Text.Encoding.UTF8.GetBytes(""), releaseSpec);
        provider.Commit(releaseSpec);

        Assert.That(provider.AccountExists(systemUser), Is.True);
    }

    [Test]
    public void Updating_code_hash_is_not_logged_at_debug()
    {
        TestLogger logger = new() { IsTrace = false };
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance, new OneLoggerLogManager(new ILogger(logger)));
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 0);
        logger.LogList.Clear();

        provider.InsertCode(_address1, new byte[] { 1 }, Frontier.Instance);

        Assert.That(logger.LogList, Has.None.Contains($"Update {_address1} C"));
    }

    [Test]
    public void Empty_commit_restore()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.Commit(Frontier.Instance);
        provider.Restore(Snapshot.Empty);
    }

    [Test]
    public void Update_balance_on_non_existing_account_throws()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        Assert.Throws<InvalidOperationException>(() => provider.AddToBalance(TestItem.AddressA, 1.Ether, Olympic.Instance));
    }

    [Test]
    public void SubtractFromBalanceAndSetNonce_matches_the_separate_calls_and_restores([Values(0u, 3u, 5u)] uint debit)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 5, 2);
        provider.InsertCode(_address1, new byte[] { 0x60, 0x01 }, Cancun.Instance);
        provider.Set(new StorageCell(_address1, 1), 0x11);
        provider.Commit(Cancun.Instance);
        provider.CommitTree(0);
        provider.TryGetAccount(_address1, out AccountStruct original);

        Snapshot snapshot = provider.TakeSnapshot();
        provider.SubtractFromBalanceAndSetNonce(_address1, debit, 3, Cancun.Instance);
        provider.TryGetAccount(_address1, out AccountStruct combined);
        provider.Restore(snapshot);
        provider.TryGetAccount(_address1, out AccountStruct restored);
        provider.SubtractFromBalance(_address1, debit, Cancun.Instance);
        provider.SetNonce(_address1, 3);
        provider.TryGetAccount(_address1, out AccountStruct separate);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(combined, Is.EqualTo(separate));
            Assert.That(combined.Balance, Is.EqualTo((UInt256)(5 - debit)));
            Assert.That(combined.Nonce, Is.EqualTo(3UL));
            Assert.That(restored, Is.EqualTo(original));
        }
    }

    [Test]
    public void SubtractFromBalanceAndSetNonce_above_the_balance_throws_without_changing_the_account()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 5);

        Assert.Throws<InsufficientBalanceException>(() => provider.SubtractFromBalanceAndSetNonce(_address1, 6, 1, Cancun.Instance));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)5));
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(0UL));
        }
    }

    [Test]
    public void Is_empty_account()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 0);
        provider.Commit(Frontier.Instance);
        bool isEmpty = !provider.TryGetAccount(_address1, out AccountStruct account) || account.IsEmpty;
        Assert.That(isEmpty, Is.True);
    }

    [Test]
    public void TryGetAccount_reports_account_with_storage_root_without_allocating()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        byte[] code = [0x60, 0x01];
        provider.CreateAccount(_address1, 5, 2);
        provider.InsertCode(_address1, code, Cancun.Instance);
        provider.Set(new StorageCell(_address1, 1), 0x11);
        provider.Commit(Cancun.Instance);
        provider.CommitTree(0);

        provider.TryGetAccount(_address1, out AccountStruct _);
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        bool exists = provider.TryGetAccount(_address1, out AccountStruct account);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists, Is.True);
            Assert.That(account.Nonce, Is.EqualTo(2UL));
            Assert.That(account.Balance, Is.EqualTo((UInt256)5));
            Assert.That(account.CodeHash, Is.EqualTo(Keccak.Compute(code).ValueHash256));
            Assert.That(account.StorageRoot, Is.EqualTo(((WorldState)provider).GetStorageRoot(_address1)));
            Assert.That(account.IsStorageEmpty, Is.False);
            Assert.That(allocated, Is.Zero);
            Assert.That(provider.TryGetAccount(TestItem.AddressB, out AccountStruct missing), Is.False);
            Assert.That(missing, Is.EqualTo(AccountStruct.TotallyEmpty));
        }
    }

    [Test]
    public void Returns_empty_byte_code_for_non_existing_accounts()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        byte[] code = provider.GetCode(TestItem.AddressA).ToArray();
        Assert.That(code, Is.Empty);
    }

    [Test]
    public void Restore_update_restore()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 0);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        Snapshot snapshot = provider.TakeSnapshot();
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.Restore(snapshot);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.Restore(snapshot);
        Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)4));
    }

    [Test]
    public void Original_balance_is_the_balance_at_transaction_start()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 1);
        provider.Commit(Frontier.Instance);

        // After a commit the committed state is the transaction start.
        provider.AddToBalance(_address1, 2, Frontier.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetOriginalBalance(_address1), Is.EqualTo((UInt256)1));
            Assert.That(provider.GetOriginalBalance(TestItem.AddressB), Is.EqualTo(UInt256.Zero));
        }

        // A transaction stacked without a commit starts at its snapshot.
        Snapshot txStart = provider.TakeSnapshot(newTransactionStart: true);
        provider.AddToBalance(_address1, 4, Frontier.Instance);
        provider.AddToBalance(_address1, 8, Frontier.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)15));
            Assert.That(provider.GetOriginalBalance(_address1), Is.EqualTo((UInt256)3));
        }

        // Reverting the transaction drops its start, back to the commit.
        provider.Restore(new Snapshot(Snapshot.Storage.Empty, txStart.StateSnapshot - 1));
        Assert.That(provider.GetOriginalBalance(_address1), Is.EqualTo((UInt256)1));

        // A write after the revert must not see the dropped start.
        provider.AddToBalance(_address1, 16, Frontier.Instance);
        Assert.That(provider.GetOriginalBalance(_address1), Is.EqualTo((UInt256)1));
    }

    [Test]
    public void Account_updates_coalesce_only_between_snapshots()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 100);
        provider.Commit(Frontier.Instance);

        Snapshot txStart = provider.TakeSnapshot(newTransactionStart: true);
        provider.SubtractFromBalance(_address1, 10, Frontier.Instance);
        provider.IncrementNonce(_address1);
        Snapshot callStart = provider.TakeSnapshot();
        provider.SubtractFromBalance(_address1, 5, Frontier.Instance);
        provider.AddToBalance(_address1, 2, Frontier.Instance);
        Snapshot callEnd = provider.TakeSnapshot();
        provider.AddToBalance(_address1, 1, Frontier.Instance);

        using (Assert.EnterMultipleScope())
        {
            // The cold read takes position 0 and each frame's updates share one change.
            Assert.That(callStart.StateSnapshot, Is.EqualTo(1));
            Assert.That(callEnd.StateSnapshot, Is.EqualTo(2));
            Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)88));
            Assert.That(provider.GetOriginalBalance(_address1), Is.EqualTo((UInt256)100));
        }

        provider.Restore(callEnd);
        Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)87));

        provider.Restore(callStart);
        AssertAccount(provider, 90, 1);

        // The restore point stays protected, so restoring it again undoes only the later update.
        provider.AddToBalance(_address1, 3, Frontier.Instance);
        provider.Restore(callStart);
        AssertAccount(provider, 90, 1);

        provider.Restore(txStart);
        AssertAccount(provider, 100, 0);

        void AssertAccount(IWorldState provider, UInt256 balance, ulong nonce)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(provider.GetBalance(_address1), Is.EqualTo(balance));
                Assert.That(provider.GetNonce(_address1), Is.EqualTo(nonce));
            }
        }
    }

    [Test]
    public void Balance_coalesced_into_a_code_update_is_restored_with_the_code()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        IReleaseSpec spec = Prague.Instance;
        byte[] code = [0x60, 0x03, 0x60, 0x00, 0xf3];
        ValueHash256 codeHash = ValueKeccak.Compute(code);
        provider.CreateAccount(_address1, 100);
        provider.Commit(spec);

        Snapshot txStart = provider.TakeSnapshot(newTransactionStart: true);
        provider.InsertCode(_address1, code, spec);
        provider.AddToBalance(_address1, 5, spec);

        // The cold read takes position 0 and the balance update joins the code change at 1.
        Assert.That(provider.TakeSnapshot().StateSnapshot, Is.EqualTo(1));

        provider.Restore(txStart);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)100));
            Assert.That(provider.GetCodeHash(_address1), Is.EqualTo(Keccak.OfAnEmptyString));
            Assert.That(CodeBatchContains((WorldState)provider, codeHash), Is.False);
        }
    }

    [Test]
    public void Coalesced_account_updates_trace_the_state_before_the_transaction()
    {
        ParityLikeTxTracer tracer = new(Build.A.Block.TestObject, null, ParityTraceTypes.StateDiff);
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 100);
        provider.Commit(Frontier.Instance);

        provider.SubtractFromBalance(_address1, 10, Frontier.Instance);
        provider.IncrementNonce(_address1);
        provider.AddToBalance(_address1, 3, Frontier.Instance);
        provider.Commit(Frontier.Instance, tracer);

        ParityAccountStateChange change = tracer.BuildResult().StateChanges![_address1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(change.Balance!.Before, Is.EqualTo((UInt256)100));
            Assert.That(change.Balance.After, Is.EqualTo((UInt256)93));
            Assert.That(change.Nonce!.Before, Is.EqualTo(UInt256.Zero));
            Assert.That(change.Nonce.After, Is.EqualTo(UInt256.One));
        }
    }

    [Test]
    public void Fee_after_a_refund_coalesced_past_a_cold_read_is_committed()
    {
        ParityLikeTxTracer tracer = new(Build.A.Block.TestObject, null, ParityTraceTypes.StateDiff);
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        Address coinbase = new(Hash2);
        provider.CreateAccount(_address1, 100);
        provider.CreateAccount(coinbase, 1);
        provider.Commit(Frontier.Instance);

        provider.TakeSnapshot(newTransactionStart: true);
        provider.SubtractFromBalance(_address1, 10, Frontier.Instance);
        Assert.That(provider.GetBalance(coinbase), Is.EqualTo(UInt256.One));
        provider.AddToBalance(_address1, 4, Frontier.Instance);
        provider.AddToBalanceAndCreateIfNotEmpty(coinbase, 6, Frontier.Instance);
        provider.Commit(Frontier.Instance, tracer);

        Dictionary<Address, ParityAccountStateChange> changes = tracer.BuildResult().StateChanges!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changes[coinbase].Balance!.After, Is.EqualTo((UInt256)7));
            Assert.That(changes[_address1].Balance!.After, Is.EqualTo((UInt256)94));
            Assert.That(provider.GetBalance(coinbase), Is.EqualTo((UInt256)7));
        }
    }

    [Test]
    public void Keep_in_cache()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 0);
        provider.Commit(Frontier.Instance);
        provider.GetBalance(_address1);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.Restore(Snapshot.Empty);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.Restore(Snapshot.Empty);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.Restore(Snapshot.Empty);
        Assert.That(provider.GetBalance(_address1), Is.EqualTo(UInt256.Zero));
    }

    [Test]
    public void Restore_in_the_middle()
    {
        byte[] code = [1];

        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 1);
        Snapshot afterCreate = provider.TakeSnapshot();
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        Snapshot afterBalance = provider.TakeSnapshot();
        provider.IncrementNonce(_address1);
        Snapshot afterNonce = provider.TakeSnapshot();
        provider.InsertCode(_address1, new byte[] { 1 }, Frontier.Instance, false);
        Snapshot afterCode = provider.TakeSnapshot();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(1UL));
            Assert.That(provider.GetBalance(_address1), Is.EqualTo(UInt256.One + 1));
            Assert.That(provider.GetCode(_address1), Is.SequenceEqualTo(code));
        }
        provider.Restore(afterCode);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(1UL));
            Assert.That(provider.GetBalance(_address1), Is.EqualTo(UInt256.One + 1));
            Assert.That(provider.GetCode(_address1), Is.SequenceEqualTo(code));
        }
        provider.Restore(afterNonce);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(1UL));
            Assert.That(provider.GetBalance(_address1), Is.EqualTo(UInt256.One + 1));
            Assert.That(provider.GetCode(_address1), Is.SequenceEqualTo(Array.Empty<byte>()));
        }
        provider.Restore(afterBalance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(0UL));
            Assert.That(provider.GetBalance(_address1), Is.EqualTo(UInt256.One + 1));
            Assert.That(provider.GetCode(_address1), Is.SequenceEqualTo(Array.Empty<byte>()));
        }
        provider.Restore(afterCreate);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(0UL));
            Assert.That(provider.GetBalance(_address1), Is.EqualTo(UInt256.One));
            Assert.That(provider.GetCode(_address1), Is.SequenceEqualTo(Array.Empty<byte>()));
        }
        provider.Restore(Snapshot.Empty);
        Assert.That(provider.AccountExists(_address1), Is.EqualTo(false));
    }

    [Test]
    public void Consecutive_updates_restore_to_every_snapshot_between_them()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 10);
        provider.Commit(Frontier.Instance);

        Snapshot beforeUpdates = provider.TakeSnapshot();
        provider.SubtractFromBalance(_address1, 1, Frontier.Instance);
        provider.IncrementNonce(_address1);
        Snapshot afterFirstUpdates = provider.TakeSnapshot();
        provider.AddToBalance(_address1, 4, Frontier.Instance);
        provider.IncrementNonce(_address1);
        provider.SubtractFromBalance(_address1, 2, Frontier.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.TakeSnapshot().StateSnapshot, Is.EqualTo(afterFirstUpdates.StateSnapshot + 1), "updates after the first overwrite it in place");
            Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)11));
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(2UL));
        }
        provider.Restore(afterFirstUpdates);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)9));
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(1UL));
        }
        provider.Restore(beforeUpdates);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)10));
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(0UL));
        }
    }

    [Test]
    public void Cached_accounts_survive_interleaved_reads_and_follow_updates_and_restore([Values(2, 33)] int otherIndex)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState state = ctx.WorldState;
        using IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        Address first = Address.FromNumber(1);
        Address other = Address.FromNumber((ulong)otherIndex);
        state.CreateAccount(first, 10);
        state.Commit(Frontier.Instance);
        Snapshot snapshot = state.TakeSnapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.GetBalance(first), Is.EqualTo((UInt256)10));
            Assert.That(state.AccountExists(other), Is.False);
        }

        state.CreateAccount(new Address(other.Bytes), 20);
        state.AddToBalance(new Address(first.Bytes), 5, Frontier.Instance);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.GetBalance(other), Is.EqualTo((UInt256)20));
            Assert.That(state.GetBalance(first), Is.EqualTo((UInt256)15));
        }

        state.Restore(snapshot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.GetBalance(first), Is.EqualTo((UInt256)10));
            Assert.That(state.AccountExists(other), Is.False);
        }
    }

    [Test]
    public void Update_after_a_cold_read_of_another_account_is_committed()
    {
        Address coinbase = TestItem.AddressB;
        Hash256 expectedRoot;
        using (Context expectedCtx = new(useFlat, UnavailableStateHeaderProvider.Instance))
        {
            IWorldState expected = expectedCtx.WorldState;
            using IDisposable _ = expected.BeginScope(IWorldState.PreGenesis);
            expected.CreateAccount(_address1, 6);
            expected.CreateAccount(coinbase, 13);
            expected.Commit(Frontier.Instance);
            expected.CommitTree(0);
            expectedRoot = expected.StateRoot;
        }

        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 10);
        provider.CreateAccount(coinbase, 10);
        provider.Commit(Frontier.Instance);
        provider.CommitTree(0);

        // Sender pays, the cold coinbase read appends its cached account as the tail, then refund and fee.
        provider.TakeSnapshot(newTransactionStart: true);
        provider.SubtractFromBalance(_address1, 5, Frontier.Instance);
        provider.GetBalance(coinbase);
        provider.AddToBalance(_address1, 1, Frontier.Instance);
        provider.AddToBalance(coinbase, 3, Frontier.Instance);
        provider.Commit(Frontier.Instance);
        provider.CommitTree(1);

        Assert.That(provider.StateRoot, Is.EqualTo(expectedRoot));
    }

    [Test]
    public void Updates_do_not_change_an_account_value_already_handed_out([Values] bool asBalanceReference)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(_address1, 1);
        provider.Commit(Frontier.Instance);
        provider.AddToBalance(_address1, 1, Frontier.Instance);

        if (asBalanceReference)
        {
            ref readonly UInt256 balance = ref provider.GetBalance(_address1);
            provider.AddToBalance(_address1, 1, Frontier.Instance);
            provider.IncrementNonce(_address1);
            Assert.That(balance, Is.EqualTo((UInt256)2));
        }
        else
        {
            Account account = ((WorldState)provider).GetAccount(_address1);
            provider.AddToBalance(_address1, 1, Frontier.Instance);
            provider.IncrementNonce(_address1);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(account.Balance, Is.EqualTo((UInt256)2));
                Assert.That(account.Nonce, Is.EqualTo(0UL));
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetBalance(_address1), Is.EqualTo((UInt256)3));
            Assert.That(provider.GetNonce(_address1), Is.EqualTo(1UL));
        }
    }

    [Test(Description = "It was failing before as touch was marking the accounts as committed but not adding to trace list")]
    public void Touch_empty_trace_does_not_throw()
    {
        ParityLikeTxTracer tracer = new(Build.A.Block.TestObject, null, ParityTraceTypes.StateDiff);

        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        provider.CreateAccount(_address1, 0);
        provider.TryGetAccount(_address1, out AccountStruct account);

        Assert.That(account.IsEmpty, Is.True);
        provider.Commit(Frontier.Instance); // commit empty account (before the empty account fix in Spurious Dragon)
        Assert.That(provider.AccountExists(_address1), Is.True);

        provider.GetBalance(_address1); // justcache
        provider.AddToBalance(_address1, 0, SpuriousDragon.Instance); // touch
        Assert.DoesNotThrow(() => provider.Commit(SpuriousDragon.Instance, tracer));
    }

    [Test]
    public void Cancelled_state_reporting_does_not_leak_changes_into_the_next_commit()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
        IWorldStateTracer cancelled = Substitute.For<IWorldStateTracer>();
        cancelled.IsTracingState.Returns(true);
        cancelled.When(static t => t.ReportBalanceChange(Arg.Any<Address>(), Arg.Any<UInt256?>(), Arg.Any<UInt256?>()))
            .Do(static _ => throw new OperationCanceledException());
        provider.CreateAccount(TestItem.AddressA, 1);

        Assert.Throws<OperationCanceledException>(() => provider.Commit(Frontier.Instance, cancelled));
        provider.Reset();
        ParityLikeTxTracer next = new(Build.A.Block.TestObject, null, ParityTraceTypes.StateDiff);
        provider.CreateAccount(TestItem.AddressB, 2);
        provider.Commit(Frontier.Instance, next);

        Assert.That(next.BuildResult().StateChanges!.Keys, Is.EqualTo(new[] { TestItem.AddressB }));
    }

    [Test]
    public void Does_not_allow_calling_stateroot_after_scope()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        Action action = () => { _ = provider.StateRoot; };
        {
            using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);
            provider.CreateAccount(TestItem.AddressA, 5);
            provider.CommitTree(0);

            Assert.That(action, Throws.Nothing);
        }

        Assert.That(action, Throws.TypeOf<InvalidOperationException>());
    }

    [Test]
    public void InsertCode_after_scope_disposal_throws()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        WorldState worldState = (WorldState)ctx.WorldState;
        IDisposable scope = worldState.BeginScope(IWorldState.PreGenesis);
        scope.Dispose();
        byte[] code = [0x00];
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        Assert.That(
            () => worldState._stateProvider.InsertCode(_address1, codeHash, code, Frontier.Instance),
            Throws.TypeOf<InvalidOperationException>());
    }

    [TestCase(0, 7)]
    [TestCase(0, 5)]
    [TestCase(2, 3)]
    public void InsertCode_persists_only_the_supplied_memory(int offset, int length)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        byte[] backingCode = Bytes.FromHexString("600160005baabb");
        ReadOnlyMemory<byte> code = backingCode.AsMemory(offset, length);
        byte[] expectedCode = code.ToArray();
        ValueHash256 codeHash = ValueKeccak.Compute(expectedCode);
        BlockHeader block;
        using (provider.BeginScope(IWorldState.PreGenesis))
        {
            provider.CreateAccount(_address1, 1);
            provider.InsertCode(_address1, codeHash, code, Prague.Instance);
            provider.Commit(Prague.Instance);
            provider.CommitTree(0);
            block = Build.A.BlockHeader.WithStateRoot(provider.StateRoot).TestObject;
        }

        using (provider.BeginScope(block))
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetCode(codeHash).ToArray(), Is.EqualTo(expectedCode));
            Assert.That(provider.GetCodeHash(_address1), Is.EqualTo(codeHash));
        }
    }

    [TestCase(false, Description = "code of a reverted deployment is dropped")]
    [TestCase(true, Description = "code redeployed after the revert is still persisted")]
    public void Code_of_restored_deployment_is_persisted_only_when_redeployed(bool redeployAfterRestore)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        IReleaseSpec spec = Prague.Instance;
        byte[] code = [0x60, 0x00, 0x60, 0x00, 0xf3];
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        provider.CreateAccount(_address1, 1);
        provider.Commit(spec);

        Snapshot snapshot = provider.TakeSnapshot();

        // A successful child CREATE with a code deposit...
        provider.CreateAccount(TestItem.AddressB, 0);
        provider.InsertCode(TestItem.AddressB, code, spec);

        // ...undone by an ancestor REVERT.
        provider.Restore(snapshot);

        if (redeployAfterRestore)
        {
            provider.CreateAccount(TestItem.AddressC, 0);
            provider.InsertCode(TestItem.AddressC, code, spec);
        }

        provider.Commit(spec);

        Assert.That(provider.AccountExists(TestItem.AddressB), Is.False);
        if (redeployAfterRestore)
        {
            Assert.That(provider.GetCode(codeHash), Is.SequenceEqualTo(code));
        }
        else
        {
            Assert.That(() => provider.GetCode(codeHash), Throws.InstanceOf<InvalidOperationException>());
        }
    }

    [Test]
    public void Code_staged_before_a_snapshot_survives_a_restore_dropping_later_code()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        IReleaseSpec spec = Prague.Instance;
        byte[] keptCode = [0x60, 0x00, 0x60, 0x00, 0xf3];
        byte[] revertedCode = [0x60, 0x01, 0x60, 0x00, 0xf3];
        ValueHash256 keptCodeHash = ValueKeccak.Compute(keptCode);
        ValueHash256 revertedCodeHash = ValueKeccak.Compute(revertedCode);

        provider.CreateAccount(TestItem.AddressB, 0);
        provider.InsertCode(TestItem.AddressB, keptCode, spec);

        Snapshot snapshot = provider.TakeSnapshot();

        provider.CreateAccount(TestItem.AddressC, 0);
        provider.InsertCode(TestItem.AddressC, revertedCode, spec);

        provider.Restore(snapshot);
        provider.Commit(spec);

        Assert.That(provider.GetCode(keptCodeHash), Is.SequenceEqualTo(keptCode));
        Assert.That(() => provider.GetCode(revertedCodeHash), Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public void Transient_code_is_readable_until_the_transaction_ends_and_is_not_persisted([Values] bool endsWithCommit, [Values] bool alsoDeployedPersistently)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        IReleaseSpec spec = Prague.Instance;
        byte[] code = [0x60, 0x02, 0x60, 0x00, 0xf3];
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        provider.CreateAccount(TestItem.AddressB, 0);
        provider.InsertTransientCode(TestItem.AddressB, codeHash, code, spec);
        if (alsoDeployedPersistently)
        {
            provider.CreateAccount(TestItem.AddressC, 0);
            provider.InsertCode(TestItem.AddressC, code, spec);
        }

        // Transient storage is discarded between EIP-8141 frames, but the code lasts the whole transaction.
        provider.ResetTransient();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.GetCode(TestItem.AddressB), Is.SequenceEqualTo(code));
            Assert.That(provider.GetCode(codeHash), Is.SequenceEqualTo(code));
        }

        // The transaction's finalization removes the account before it ends.
        provider.DeleteAccount(TestItem.AddressB);
        if (endsWithCommit) provider.Commit(spec, commitRoots: false);
        else provider.DiscardTransientCode();
        if (!alsoDeployedPersistently)
        {
            Assert.That(() => provider.GetCode(codeHash), Throws.InstanceOf<InvalidOperationException>());
        }

        provider.Commit(spec);

        if (alsoDeployedPersistently)
        {
            Assert.That(provider.GetCode(codeHash), Is.SequenceEqualTo(code));
        }
        else
        {
            Assert.That(() => provider.GetCode(codeHash), Throws.InstanceOf<InvalidOperationException>());
        }
    }

    [Test]
    public void Code_committed_before_a_restore_is_still_persisted()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        IReleaseSpec spec = Prague.Instance;
        byte[] code = [0x60, 0x00, 0x60, 0x00, 0xf3];
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        provider.CreateAccount(TestItem.AddressB, 0);
        provider.InsertCode(TestItem.AddressB, code, spec);
        provider.Commit(spec, commitRoots: false);

        // A later transaction deploying the same code and reverting must not drop the
        // committed deployment's code.
        Snapshot snapshot = provider.TakeSnapshot();
        provider.CreateAccount(TestItem.AddressC, 0);
        provider.InsertCode(TestItem.AddressC, code, spec);
        provider.Restore(snapshot);

        provider.Commit(spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.AccountExists(TestItem.AddressB), Is.True);
            Assert.That(provider.GetCode(codeHash), Is.SequenceEqualTo(code));
        }
    }

    [Test]
    public void Failed_code_copy_leaves_the_next_insertion_revertible()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable scope = provider.BeginScope(IWorldState.PreGenesis);
        provider.CreateAccount(TestItem.AddressB, 0);
        byte[] code = [0x60, 0x00];
        ValueHash256 hash = ValueKeccak.Compute(code);
        ReadOnlyMemory<byte> released;
        using MemDb db = new();
        using (DbSpanMemoryManager owner = new(db, stackalloc byte[2]))
        {
            released = owner.Memory;
        }

        Assert.Throws<ObjectDisposedException>(() => provider.InsertCode(TestItem.AddressB, hash, released, Prague.Instance));

        Snapshot snapshot = provider.TakeSnapshot();
        provider.InsertCode(TestItem.AddressB, hash, code, Prague.Instance);
        provider.Restore(snapshot);
        Assert.Throws<InvalidOperationException>(() => provider.GetCode(hash));
    }

    [Test]
    public void Code_committed_before_a_restore_is_still_persisted_when_the_insert_filter_evicted_it()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        IReleaseSpec spec = Prague.Instance;
        byte[] code = [0x60, 0x00, 0x60, 0x00, 0xf3];
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        provider.CreateAccount(TestItem.AddressB, 0);
        provider.InsertCode(TestItem.AddressB, code, spec);
        provider.Commit(spec, commitRoots: false);

        // Drop the committed entry from the insert filter, which is the only way the code batch
        // probe becomes reachable. Overflowing the filter instead would leave the coverage to its
        // 3-random eviction sampling, which can silently keep the entry.
        EvictFromCodeInsertFilter((WorldState)provider, codeHash);

        Snapshot snapshot = provider.TakeSnapshot();
        provider.CreateAccount(TestItem.AddressC, 0);
        bool reachedCodeBatch = provider.InsertCode(TestItem.AddressC, codeHash, code, spec);
        Assert.That(reachedCodeBatch, Is.True, "the insert filter short-circuited the re-insert");
        provider.Restore(snapshot);

        provider.Commit(spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider.AccountExists(TestItem.AddressB), Is.True);
            Assert.That(provider.GetCode(codeHash), Is.SequenceEqualTo(code));
        }
    }

    [Test]
    public void Re_inserting_code_the_batch_already_holds_is_counted_once()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        IReleaseSpec spec = Prague.Instance;
        byte[] code = [0x60, 0x00, 0x60, 0x00, 0xf3];
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        provider.CreateAccount(TestItem.AddressB, 0);
        provider.InsertCode(TestItem.AddressB, code, spec);

        (long stagedWrites, long stagedBytes) = ReadCodeWriteCounters((WorldState)provider);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stagedWrites, Is.EqualTo(1));
            Assert.That(stagedBytes, Is.EqualTo(code.Length));
        }

        // Folds the counters into the globals and resets them, leaving the batch entry in place.
        provider.Commit(spec, commitRoots: false);
        EvictFromCodeInsertFilter((WorldState)provider, codeHash);

        provider.CreateAccount(TestItem.AddressC, 0);
        bool reachedCodeBatch = provider.InsertCode(TestItem.AddressC, codeHash, code, spec);
        Assert.That(reachedCodeBatch, Is.True, "the insert filter short-circuited the re-insert");

        // The batch already holds the only entry that reaches CodeDb, and no journal entry backs a
        // second count, so counting the re-insert would drift permanently.
        (long codeWrites, long codeBytesWritten) = ReadCodeWriteCounters((WorldState)provider);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeWrites, Is.Zero);
            Assert.That(codeBytesWritten, Is.Zero);
        }
    }

    [Test]
    public void Code_re_staged_for_an_account_already_carrying_the_hash_is_rolled_back([Values] bool warmAccountBeforeSnapshot)
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        IReleaseSpec spec = Prague.Instance;
        byte[] code = [0x60, 0x00, 0x60, 0x00, 0xf3];
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        provider.CreateAccount(TestItem.AddressB, 0);
        provider.InsertCode(TestItem.AddressB, code, spec);
        // Flushes the batch to CodeDb, leaving the account carrying the hash with nothing staged.
        provider.Commit(spec);

        EvictFromCodeInsertFilter((WorldState)provider, codeHash);
        EvictFromPersistedCodeHint((WorldState)provider, codeHash);

        // Warming the account first leaves the snapshot at the head of the change log, so the restore
        // below unwinds no account change at all and only the re-stage is left to drop.
        if (warmAccountBeforeSnapshot) provider.GetNonce(TestItem.AddressB);

        // Re-delegating an EIP-7702 authority to the target it already points at, with ContainsCode
        // only a hint: nothing suppresses the re-stage, and it pushes no code-hash change to anchor to.
        Snapshot snapshot = provider.TakeSnapshot();
        bool reachedCodeBatch = provider.InsertCode(TestItem.AddressB, codeHash, code, spec);
        Assert.That(reachedCodeBatch, Is.True, "the re-insert never reached the code batch");

        provider.Restore(snapshot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CodeBatchContains((WorldState)provider, codeHash), Is.False,
                "the re-stage outlived the changes it was made under");

            // Dropping the re-stage is only safe because the code is already durable, which is what lets
            // the account keep carrying its hash.
            Assert.That(provider.GetCode(codeHash), Is.SequenceEqualTo(code));
        }

        (long codeWrites, long codeBytesWritten) = ReadCodeWriteCounters((WorldState)provider);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeWrites, Is.Zero);
            Assert.That(codeBytesWritten, Is.Zero);
        }
    }

    [Test]
    public void Code_staged_by_discarded_changes_is_not_persisted()
    {
        using Context ctx = new(useFlat, UnavailableStateHeaderProvider.Instance);
        IWorldState provider = ctx.WorldState;
        using IDisposable _ = provider.BeginScope(IWorldState.PreGenesis);

        IReleaseSpec spec = Prague.Instance;
        byte[] code = [0x60, 0x00, 0x60, 0x00, 0xf3];
        ValueHash256 codeHash = ValueKeccak.Compute(code);

        provider.CreateAccount(TestItem.AddressB, 0);
        provider.InsertCode(TestItem.AddressB, code, spec);

        // Drops the uncommitted changes while keeping block-level state, as CallAndRestore does.
        provider.Reset(resetBlockChanges: false);

        // The reset is the second RestoreCodeInserts caller, so it rolls the counters back too.
        (long codeWrites, long codeBytesWritten) = ReadCodeWriteCounters((WorldState)provider);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(codeWrites, Is.Zero);
            Assert.That(codeBytesWritten, Is.Zero);
        }

        provider.Commit(spec);

        Assert.That(provider.AccountExists(TestItem.AddressB), Is.False);
        Assert.That(() => provider.GetCode(codeHash), Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public void Same_code_can_be_redeployed_across_overlay_resets()
    {
        IContainer? containerToDispose = null;
        IWorldStateManager manager;
        if (useFlat)
        {
            (_, IContainer container) = TestWorldStateFactory.CreateFlatScopeProvider(UnavailableStateHeaderProvider.Instance);
            containerToDispose = container;
            manager = container.Resolve<IWorldStateManager>();
        }
        else
        {
            IDbProvider dbProvider = TestMemDbProvider.Init();
            manager = TestWorldStateFactory.CreateWorldStateManagerForTest(dbProvider, LimboLogs.Instance);
        }

        try
        {
            using IOverridableWorldScope overridableScope = manager.CreateOverridableWorldScope();
            IWorldState worldState = new WorldState(overridableScope.WorldState, LimboLogs.Instance);

            byte[] code = [0x60, 0x60, 0x60, 0x40, 0x52, 0x00];
            Address addr = TestItem.AddressA;
            IReleaseSpec spec = Prague.Instance;

            // First scope — deploy + commit. Commit triggers CommitCodeAsync which, before
            // the fix, marked the shared filter on StateProvider as "persisted".
            using (worldState.BeginScope(IWorldState.PreGenesis))
            {
                worldState.CreateAccount(addr, 0);
                worldState.InsertCode(addr, code, spec);
                worldState.Commit(spec);

                Assert.That(worldState.GetCode(addr), Is.SequenceEqualTo(code));
            }

            // End of scope #1 — overlay's temp KV is discarded.
            overridableScope.ResetOverrides();

            // Second scope — same hash, fresh overlay. Before the fix, InsertCode consulted
            // the stale "persisted" filter, skipped the _codeBatch write, and the next
            // GetCode threw "Code 0x… is missing from the database".
            using (worldState.BeginScope(IWorldState.PreGenesis))
            {
                worldState.CreateAccount(addr, 0);
                worldState.InsertCode(addr, code, spec);

                Action getCode = () => worldState.GetCode(addr);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(getCode, Throws.Nothing);
                    Assert.That(worldState.GetCode(addr), Is.SequenceEqualTo(code));
                }
            }
        }
        finally
        {
            containerToDispose?.Dispose();
        }
    }

    /// <summary>
    /// Drops the code db's "already persisted" hint for a code hash, as a node restart would.
    /// No-op for code dbs that keep no hint, which already report <c>ContainsCode</c> false.
    /// </summary>
    private static void EvictFromPersistedCodeHint(WorldState worldState, in ValueHash256 codeHash)
    {
        object? codeDb = typeof(StateProvider)
            .GetField("_codeDb", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(worldState._stateProvider);
        AssociativeKeyCache<ValueHash256>? hint = codeDb?.GetType()
            .GetField("_persistedHint", BindingFlags.Instance | BindingFlags.NonPublic)?
            .GetValue(codeDb) as AssociativeKeyCache<ValueHash256>;
        hint?.Delete(codeHash);
    }

    /// <summary>Reports whether code staged for CodeDb is still pending in the batch.</summary>
    private static bool CodeBatchContains(WorldState worldState, in ValueHash256 codeHash)
    {
        Dictionary<Hash256AsKey, byte[]>? batch = (Dictionary<Hash256AsKey, byte[]>?)typeof(StateProvider)
            .GetField("_codeBatch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(worldState._stateProvider);
        return batch?.ContainsKey(new Hash256(codeHash)) ?? false;
    }

    /// <summary>Reads the scope's un-flushed code-write counters.</summary>
    private static (long CodeWrites, long CodeBytesWritten) ReadCodeWriteCounters(WorldState worldState)
    {
        LocalMetrics metrics = (LocalMetrics)typeof(WorldState)
            .GetField("_localMetrics", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(worldState)!;
        return (metrics.CodeWrites, metrics.CodeBytesWritten);
    }

    /// <summary>Removes a code hash from <c>StateProvider</c>'s insert filter, as a capacity eviction would.</summary>
    private static void EvictFromCodeInsertFilter(WorldState worldState, in ValueHash256 codeHash)
    {
        AssociativeKeyCache<ValueHash256> filter = (AssociativeKeyCache<ValueHash256>)typeof(StateProvider)
            .GetField("_blockCodeInsertFilter", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(worldState._stateProvider)!;
        Assert.That(filter.Delete(codeHash), Is.True, "the code hash was not in the insert filter");
    }

    private sealed class BalanceOverlay(Address address, bool hasStorage = false) : IStateReadOverlay
    {
        public bool TryGetAccount(Address candidate, Account? underlying, out Account? overlaid)
        {
            overlaid = (underlying ?? Account.TotallyEmpty).WithChangedBalance(99);
            return candidate == address;
        }

        public bool TryGetStorage(Address candidate, in UInt256 index, out UInt256 value)
        {
            value = default;
            return false;
        }

        public bool HasStorage(Address candidate) => hasStorage && candidate == address;
    }
}

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class CodeDbTests
{
    [TestCase(true, true)]
    [TestCase(false, false)]
    public void KeyValueWithBatchingBackedCodeDb_ContainsCode_respects_isPersistent_flag(bool isPersistent, bool expectedContains)
    {
        IKeyValueStoreWithBatching backing = new MemDb();
        TrieStoreScopeProvider.KeyValueWithBatchingBackedCodeDb codeDb = new(backing, isPersistent);
        ValueHash256 hash = Keccak.Compute("any code").ValueHash256;

        codeDb.MarkCodePersisted(hash);

        Assert.That(codeDb.ContainsCode(hash), Is.EqualTo(expectedContains));
    }

    public enum CodeReader { Execution, ExecutionNative, StateReader }

    [Test]
    public void Code_reads_do_not_fill_the_block_cache([Values] CodeReader reader)
    {
        // Execution caches code as CodeInfo, and RPC reads are free to issue; code keys are hashes, so a cached
        // block holds no likely next read, and a block of distinct 64 KiB contracts would evict on every read.
        TestMemDb backing = reader == CodeReader.ExecutionNative ? new NativeTestMemDb() : new TestMemDb();
        byte[] code = [0x60, 0x00];
        ValueHash256 hash = Keccak.Compute(code).ValueHash256;
        backing[hash.Bytes] = code;
        ReadOnlyMemory<byte> read = reader == CodeReader.StateReader
            ? new StateReader(Substitute.For<ITrieStore>(), backing, LimboLogs.Instance).GetCode(hash)
            : new TrieStoreScopeProvider.KeyValueWithBatchingBackedCodeDb(backing, isPersistent: true).GetCode(hash);

        Assert.That(read, Is.SequenceEqualTo(code));
        backing.KeyWasReadWithFlags(hash.Bytes.ToArray(), ReadFlags.HintCacheMiss);
    }

    [Test]
    public void Missing_code_reads_as_null_not_empty([Values] bool native)
    {
        // Null tells callers to fall back or fail; empty would silently run no code.
        TestMemDb backing = native ? new NativeTestMemDb() : new TestMemDb();
        ReadOnlyMemory<byte> read = new TrieStoreScopeProvider.KeyValueWithBatchingBackedCodeDb(backing, isPersistent: true)
            .GetCode(Keccak.Compute([0x60, 0x00]).ValueHash256);

        Assert.That(read.IsNull(), Is.True);
    }
}
