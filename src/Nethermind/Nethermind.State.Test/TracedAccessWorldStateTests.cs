// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NUnit.Framework;

namespace Nethermind.Store.Test;

/// <summary>
/// Tests for <see cref="TracedAccessWorldState"/> — verifies that state operations
/// correctly record account reads, balance changes, nonce changes, code changes,
/// and storage reads/writes into the generating <see cref="BlockAccessListAtIndex"/>.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
[Parallelizable(ParallelScope.All)]
public class TracedAccessWorldStateTests(bool parallel)
{
    private static readonly IReleaseSpec Spec = Amsterdam.Instance;

    private (TracedAccessWorldState tws, IDisposable scope) CreateTracingState(
        Action<IWorldState>? genesisSetup = null, Func<IWorldState, IWorldState>? decorate = null)
    {
        IWorldState inner = TestWorldStateFactory.CreateForTest();
        Hash256 stateRoot;
        using (inner.BeginScope(IWorldState.PreGenesis))
        {
            genesisSetup?.Invoke(inner);
            inner.Commit(Spec, isGenesis: true);
            inner.CommitTree(0);
            stateRoot = inner.StateRoot;
        }

        BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(0).TestObject;
        TracedAccessWorldState tws = new(decorate?.Invoke(inner) ?? inner, parallel: parallel);
        tws.SetGeneratingBlockAccessList(new());
        IDisposable scope = tws.BeginScope(baseBlock);
        tws.SetIndex(0);
        return (tws, scope);
    }

    /// <summary>Builds an untraced decorator — one that was never handed a slice — over an account A at nonce 0.</summary>
    private (TracedAccessWorldState tws, IWorldState inner, IDisposable scope) CreateIdleState()
    {
        IWorldState inner = TestWorldStateFactory.CreateForTest();
        Hash256 stateRoot;
        using (inner.BeginScope(IWorldState.PreGenesis))
        {
            inner.CreateAccount(TestItem.AddressA, 0);
            inner.Commit(Spec, isGenesis: true);
            inner.CommitTree(0);
            stateRoot = inner.StateRoot;
        }

        TracedAccessWorldState tws = new(inner, parallel);
        BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(0).TestObject;
        return (tws, inner, tws.BeginScope(baseBlock));
    }

    [TestCase("SetIndex")]
    [TestCase("IncrementIndex")]
    [TestCase("Clear")]
    public void Control_member_without_generating_block_access_list_throws_actionable_exception(string member)
    {
        (TracedAccessWorldState tws, _, IDisposable scope) = CreateIdleState();
        using (scope)
        {
            Action call = member switch
            {
                "SetIndex" => () => tws.SetIndex(0),
                "IncrementIndex" => tws.IncrementIndex,
                _ => tws.Clear
            };

            Assert.That(call, Throws.InvalidOperationException.With.Message.EqualTo(
                "Block access list tracing requires a generating block access list to be set."));
        }
    }

    [TestCase("SetNonce")]
    [TestCase("SubtractFromBalanceAndSetNonce")]
    [TestCase("CreateAccount")]
    [TestCase("CreateAccountIfNotExists")]
    [TestCase("DeleteAccount")]
    public void Mutation_without_generating_block_access_list_delegates_without_recording(string member)
    {
        (TracedAccessWorldState tws, IWorldState inner, IDisposable scope) = CreateIdleState();
        using (scope)
        {
            (Action mutate, Func<bool> applied) = member switch
            {
                "SetNonce" => ((Action)(() => tws.SetNonce(TestItem.AddressA, 1)), (Func<bool>)(() => inner.GetNonce(TestItem.AddressA) == 1)),
                "SubtractFromBalanceAndSetNonce" => (() =>
                {
                    inner.AddToBalance(TestItem.AddressA, 5, Spec);
                    tws.SubtractFromBalanceAndSetNonce(TestItem.AddressA, 2, 1, Spec);
                }, () => inner.GetBalance(TestItem.AddressA) == 3 && inner.GetNonce(TestItem.AddressA) == 1),
                "CreateAccount" => (() => tws.CreateAccount(TestItem.AddressB, 5), () => inner.GetBalance(TestItem.AddressB) == 5),
                "CreateAccountIfNotExists" => (() => tws.CreateAccountIfNotExists(TestItem.AddressB, 5), () => inner.GetBalance(TestItem.AddressB) == 5),
                _ => (() => tws.DeleteAccount(TestItem.AddressA), () => !inner.AccountExists(TestItem.AddressA))
            };

            mutate();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(applied(), Is.True);
                Assert.That(tws.GetGeneratingBlockAccessList(), Is.Null);
            }
        }
    }

    [Test]
    public void Balance_create_returns_true_only_for_first_creation(
        [Values] bool initiallyExists, [Values(0u, 1u)] uint balanceChange)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
        {
            if (initiallyExists) ws.CreateAccount(TestItem.AddressA, 0);
        });
        using (scope)
        {
            bool created = tws.AddToBalanceAndCreateIfNotExists(TestItem.AddressA, balanceChange, Spec, out UInt256 oldBalance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(created, Is.EqualTo(!initiallyExists));
                Assert.That(oldBalance, Is.EqualTo(UInt256.Zero));
            }

            created = tws.AddToBalanceAndCreateIfNotExists(TestItem.AddressA, balanceChange, Spec, out oldBalance);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(created, Is.False);
                Assert.That(oldBalance, Is.EqualTo((UInt256)balanceChange));
                Assert.That(tws.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)(2 * balanceChange)));
            }
        }
    }

    [Test]
    public void Zero_credit_lists_the_account_without_a_balance_change([Values] bool initiallyExists, [Values] bool twice)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
        {
            if (initiallyExists) ws.CreateAccount(TestItem.AddressA, 5);
        });
        using (scope)
        {
            tws.AddToBalanceAndCreateIfNotExists(TestItem.AddressA, UInt256.Zero, Spec, out _);
            if (twice) tws.AddToBalanceAndCreateIfNotExists(TestItem.AddressA, UInt256.Zero, Spec, out _);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.AccountExists, Is.True);
                Assert.That(ac.BalanceChange, Is.Null);
                Assert.That(tws.GetBalance(TestItem.AddressA), Is.EqualTo(initiallyExists ? (UInt256)5 : UInt256.Zero));
            }
        }
    }

    [TestCase(true, 50u, 100u, 150u, TestName = "AddToBalance")]
    [TestCase(false, 30u, 100u, 70u, TestName = "SubtractFromBalance")]
    public void BalanceOp_RecordsBalanceChange(
        bool isAdd, uint delta, uint initialBalance, uint expectedBalance)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, initialBalance));
        using (scope)
        {
            if (isAdd)
            {
                tws.AddToBalance(TestItem.AddressA, delta, Spec, out _);
            }
            else
            {
                tws.SubtractFromBalance(TestItem.AddressA, delta, Spec, out _);
            }

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.BalanceChange, Is.Not.Null);
                Assert.That(ac.BalanceChange!.Value.Value, Is.EqualTo((UInt256)expectedBalance));
            }
        }
    }

    [TestCase(true, 1ul, 1ul, TestName = "IncrementNonce")]
    [TestCase(false, 5ul, 5ul, TestName = "SetNonce")]
    public void NonceOp_RecordsNonceChange(
        bool isIncrement, ulong value, ulong expectedNonce)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            if (isIncrement)
            {
                tws.IncrementNonce(TestItem.AddressA, value, out _);
            }
            else
            {
                tws.SetNonce(TestItem.AddressA, value);
            }

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.NonceChange, Is.Not.Null);
                Assert.That(ac.NonceChange!.Value.Value, Is.EqualTo(expectedNonce));
            }
        }
    }

    [Test]
    public void SubtractFromBalanceAndSetNonce_RecordsBalanceAndNonceChanges()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 100));
        using (scope)
        {
            tws.SubtractFromBalanceAndSetNonce(TestItem.AddressA, 30, 1, Spec);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.BalanceChange!.Value.Value, Is.EqualTo((UInt256)70));
                Assert.That(ac.NonceChange!.Value.Value, Is.EqualTo(1UL));
                Assert.That(tws.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)70));
                Assert.That(tws.GetNonce(TestItem.AddressA), Is.EqualTo(1UL));
            }
        }
    }

    [TestCase(1ul, 1ul, false, TestName = "SetNonce_UnchangedValue_RecordsNoNonceChange")]
    [TestCase(1ul, 2ul, true, TestName = "SetNonce_ChangedValue_RecordsNonceChange")]
    public void SetNonce_RecordsNonceChange_OnlyWhenValueChanges(
        ulong initialNonce, ulong newNonce, bool expectRecorded)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0, initialNonce));
        using (scope)
        {
            tws.SetNonce(TestItem.AddressA, newNonce);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            if (expectRecorded)
            {
                Assert.That(ac, Is.Not.Null);
#pragma warning disable NUnit2045 // The nullable value must be checked before accessing its contents.
                Assert.That(ac!.NonceChange, Is.Not.Null);
#pragma warning restore NUnit2045
                Assert.That(ac.NonceChange!.Value.Value, Is.EqualTo(newNonce));
            }
            else
            {
                Assert.That(ac, Is.Null);
            }
        }
    }

    [Test]
    public void InsertCode_RecordsCodeChange()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            byte[] code = [0x60, 0x00];
            ValueHash256 codeHash = ValueKeccak.Compute(code);
            tws.InsertCode(TestItem.AddressA, codeHash, code, Spec);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.CodeChange, Is.Not.Null);
                Assert.That(ac.CodeChange!.Value.Code, Is.EqualTo(code));
            }
        }
    }

    [Test]
    public void TryGetAccount_UsesCurrentCodeChange_WhenInnerStateDoesNotMutateCode()
    {
        IWorldState inner = TestWorldStateFactory.CreateForTest();
        Hash256 stateRoot;
        using (inner.BeginScope(IWorldState.PreGenesis))
        {
            inner.Commit(Spec, isGenesis: true);
            inner.CommitTree(0);
            stateRoot = inner.StateRoot;
        }

        BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(0).TestObject;
        ReadOnlyAccountChanges accountChanges = Build.An.AccountChanges
            .WithAddress(TestItem.AddressA)
            .TestObject;
        ReadOnlyBlockAccessList suggestedBal = Build.A.BlockAccessList.WithAccountChanges(accountChanges).TestObject;

        BlockAccessListBasedWorldState balWorldState = new(inner, LimboLogs.Instance);
        balWorldState.SetBlockAccessIndex(0);
        Block block = Build.A.Block.WithHeader(baseBlock).WithBlockAccessList(suggestedBal).TestObject;
        balWorldState.Setup(block);
        // Reads not covered by the BAL fall through to the parent reader; in this fixture the
        // inner state itself (scoped against genesis) is the parent.
        balWorldState.SetParentReader(inner);

        TracedAccessWorldState tws = new(balWorldState, parallel: true);
        tws.SetGeneratingBlockAccessList(new());
        using (tws.BeginScope(baseBlock))
        {
            tws.SetIndex(0);
            byte[] code = [0x60, 0x00];
            ValueHash256 codeHash = ValueKeccak.Compute(code);
            tws.InsertCode(TestItem.AddressA, codeHash, code, Spec);

            bool exists = tws.TryGetAccount(TestItem.AddressA, out AccountStruct account);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exists, Is.True);
                Assert.That(account.CodeHash, Is.EqualTo(codeHash));
                Assert.That(account.HasCode, Is.True);
            }
        }
    }

    [Test]
    public void Set_RecordsStorageChange([Values] bool supplyCurrentValue)
    {
        StorageCell cell = new(TestItem.AddressA, 1);
        CountingWorldStateDecorator decorator = null!;
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0), ws => decorator = new(ws));
        using (scope)
        {
            tws.Get(in cell, out UInt256 currentValue);
            int reads = decorator.Reads;
            if (supplyCurrentValue)
                tws.Set(in cell, UInt256.One, in currentValue);
            else
                tws.Set(in cell, UInt256.One);

            int expectedReads = supplyCurrentValue ? 0 : 1;
#if DEBUG
            // The supplied-current-value assertion reads the underlying state in checked builds.
            expectedReads++;
#endif
            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.StorageChangeCount, Is.EqualTo(1));
                Assert.That(ac.HasStorageChange((UInt256)1), Is.True);
                Assert.That(decorator.Writes, Is.EqualTo(1));
                Assert.That(decorator.Reads - reads, Is.EqualTo(expectedReads));
            }
        }
    }

    private static readonly UInt256[] StorageWriteValues = [0, 1, 2, ulong.MaxValue, UInt256.MaxValue];

    [Test]
    public void Set_WithCurrentValue_PreservesOriginalAndRollback([ValueSource(nameof(StorageWriteValues))] UInt256 next, [Values] bool evictReadCache)
    {
        StorageCell cell = new(TestItem.AddressA, 1);
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
        {
            ws.CreateAccount(TestItem.AddressA, 0);
            ws.Set(in cell, UInt256.One);
        });
        using (scope)
        {
            Snapshot snapshot = tws.TakeSnapshot();
            tws.Get(in cell, out UInt256 currentValue);
            tws.Set(in cell, in next, in currentValue);
            tws.GetOriginal(in cell, out UInt256 original);
            if (evictReadCache) tws.Get(new StorageCell(cell.Address, 2), out _);
            tws.Get(in cell, out UInt256 actual);
            AccountChangesAtIndex changes = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(cell.Address)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(original, Is.EqualTo(UInt256.One));
                Assert.That(actual, Is.EqualTo(next));
                Assert.That(changes.StorageChangeCount, Is.EqualTo(next == 1 ? 0 : 1));
            }

            tws.Get(in cell, out actual);
            Assert.That(actual, Is.EqualTo(next));

            tws.Restore(snapshot);
            tws.Get(in cell, out actual);
            Assert.That(actual, Is.EqualTo(UInt256.One));
            tws.Get(in cell, out actual);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual, Is.EqualTo(UInt256.One));
                Assert.That(tws.GetGeneratingBlockAccessList()!.GetAccountChanges(cell.Address)!.StorageChangeCount, Is.Zero);
            }
        }
    }

    [TestCase(false, TestName = "Get_RecordsStorageRead")]
    [TestCase(true, TestName = "GetOriginal_RecordsStorageRead")]
    public void StorageRead_RecordsStorageRead(bool useGetOriginal)
    {
        StorageCell cell = new(TestItem.AddressA, 2);
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            tws.Get(cell, out _);
            if (useGetOriginal)
            {
                tws.GetOriginal(in cell, out _);
            }

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            Assert.That(ac, Is.Not.Null);
#pragma warning disable NUnit2045 // The collection shape must be checked before indexing or taking its first element.
            Assert.That(ac!.StorageReads, Has.Count.EqualTo(1));
#pragma warning restore NUnit2045
            Assert.That(ac.StorageReads.First(), Is.EqualTo((UInt256)2));
        }
    }

    private static void ReadSlot(TracedAccessWorldState tws, int slot) => tws.Get(new StorageCell(TestItem.AddressA, (UInt256)slot), out _);

    private static void WriteSlot(TracedAccessWorldState tws, int slot, ulong value) => tws.Set(new StorageCell(TestItem.AddressA, (UInt256)slot), value);

    private static IEnumerable<TestCaseData> StorageAccessOrderCases()
    {
        yield return new TestCaseData((Action<TracedAccessWorldState>)(ws => { ReadSlot(ws, 1); WriteSlot(ws, 1, 5); }), new[] { 1 }, Array.Empty<int>())
            .SetName("ReadThenWrite_RecordsOnlyChange");
        yield return new TestCaseData((Action<TracedAccessWorldState>)(ws => { WriteSlot(ws, 1, 5); ReadSlot(ws, 2); ReadSlot(ws, 1); ReadSlot(ws, 2); }), new[] { 1 }, new[] { 2 })
            .SetName("WriteThenRead_RecordsOnlyChange");
        yield return new TestCaseData((Action<TracedAccessWorldState>)(ws => { WriteSlot(ws, 1, 5); ReadSlot(ws, 1); WriteSlot(ws, 1, 0); ReadSlot(ws, 2); }), Array.Empty<int>(), new[] { 1, 2 })
            .SetName("WriteBackToOriginal_RecordsRead");
        yield return new TestCaseData((Action<TracedAccessWorldState>)(ws =>
            {
                WriteSlot(ws, 3, 7);
                Snapshot snapshot = ws.TakeSnapshot();
                WriteSlot(ws, 1, 5);
                ReadSlot(ws, 1);
                ReadSlot(ws, 2);
                ws.Restore(snapshot);
                ReadSlot(ws, 3);
            }), new[] { 3 }, new[] { 1, 2 })
            .SetName("RevertedWrite_KeepsReads");
    }

    [TestCaseSource(nameof(StorageAccessOrderCases))]
    public void Storage_access_order_records_each_slot_once(Action<TracedAccessWorldState> access, int[] changedSlots, int[] readSlots)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws => ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            access(tws);

            AccountChangesAtIndex ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac.StorageChanges.Select(static change => change.Key), Is.EquivalentTo(changedSlots.Select(static s => (UInt256)s)));
                Assert.That(ac.StorageReads, Is.EquivalentTo(readSlots.Select(static s => (UInt256)s)));
            }
        }
    }

    [Test]
    public void Storage_reads_and_writes_merge_across_transactions()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws => ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            GeneratedBlockAccessList block = new();

            WriteSlot(tws, 1, 5);
            ReadSlot(tws, 2);
            ReadSlot(tws, 1);
            block.Merge(tws.GetGeneratingBlockAccessList()!);
            tws.Commit(Spec);
            tws.Clear();
            tws.IncrementIndex();

            ReadSlot(tws, 1);
            ReadSlot(tws, 3);
            WriteSlot(tws, 3, 7);
            ReadSlot(tws, 4);
            block.Merge(tws.GetGeneratingBlockAccessList()!);

            GeneratedAccountChanges account = block.GetAccountChanges(TestItem.AddressA)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(account.StorageChanges.Select(static s => (s.Key, s.Changes.Single())),
                    Is.EquivalentTo(new[] { ((UInt256)1, new StorageChange(0, 5)), ((UInt256)3, new StorageChange(1, 7)) }));
                Assert.That(account.StorageReads, Is.EquivalentTo(new UInt256[] { 2, 4 }));
            }
        }
    }

    private static IEnumerable<TestCaseData> ReadRecordsAccountReadCases()
    {
        byte[] codeForCodeOp = [0x60, 0x01];
        byte[] codeForHashOp = [0x60, 0x02];
        byte[] codeForIsContractOp = [0x60, 0x03];

        yield return new TestCaseData(
            (Action<IWorldState>)(ws => ws.CreateAccount(TestItem.AddressA, 42)),
            (Action<TracedAccessWorldState>)(tws =>
                Assert.That(tws.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)42))))
            .SetName("GetBalance_RecordsAccountRead");

        yield return new TestCaseData(
            (Action<IWorldState>)(ws =>
            {
                ws.CreateAccount(TestItem.AddressA, 0);
                ws.IncrementNonce(TestItem.AddressA, 1, out _);
            }),
            (Action<TracedAccessWorldState>)(tws =>
                Assert.That(tws.GetNonce(TestItem.AddressA), Is.EqualTo(1UL))))
            .SetName("GetNonce_RecordsAccountRead");

        yield return new TestCaseData(
            (Action<IWorldState>)(ws =>
            {
                ws.CreateAccount(TestItem.AddressA, 0);
                ws.InsertCode(TestItem.AddressA, ValueKeccak.Compute(codeForCodeOp), codeForCodeOp, Spec);
            }),
            (Action<TracedAccessWorldState>)(tws =>
                Assert.That(tws.GetCode(TestItem.AddressA), Is.SequenceEqualTo(codeForCodeOp))))
            .SetName("GetCode_RecordsAccountRead");

        yield return new TestCaseData(
            (Action<IWorldState>)(ws =>
            {
                ws.CreateAccount(TestItem.AddressA, 0);
                ws.InsertCode(TestItem.AddressA, ValueKeccak.Compute(codeForHashOp), codeForHashOp, Spec);
            }),
            (Action<TracedAccessWorldState>)(tws =>
                Assert.That(tws.GetCodeHash(TestItem.AddressA), Is.EqualTo(ValueKeccak.Compute(codeForHashOp)))))
            .SetName("GetCodeHash_RecordsAccountRead");

        yield return new TestCaseData(
            (Action<IWorldState>)(ws =>
            {
                ws.CreateAccount(TestItem.AddressA, 0);
                ws.InsertCode(TestItem.AddressA, ValueKeccak.Compute(codeForIsContractOp), codeForIsContractOp, Spec);
            }),
            (Action<TracedAccessWorldState>)(tws =>
                Assert.That(tws.IsContract(TestItem.AddressA), Is.True)))
            .SetName("IsContract_RecordsAccountRead");

        yield return new TestCaseData(
            (Action<IWorldState>)(ws => ws.CreateAccount(TestItem.AddressA, 0)),
            (Action<TracedAccessWorldState>)(tws =>
                Assert.That(tws.AccountExists(TestItem.AddressA), Is.True)))
            .SetName("AccountExists_RecordsAccountRead");

        yield return new TestCaseData(
            (Action<IWorldState>)(ws => ws.CreateAccount(TestItem.AddressA, 0)),
            (Action<TracedAccessWorldState>)(tws =>
                Assert.That(tws.IsDeadAccount(TestItem.AddressA), Is.True)))
            .SetName("IsDeadAccount_RecordsAccountRead");

        yield return new TestCaseData(
            (Action<IWorldState>)(ws => ws.CreateAccount(TestItem.AddressA, 77)),
            (Action<TracedAccessWorldState>)(tws =>
            {
                bool found = tws.TryGetAccount(TestItem.AddressA, out AccountStruct account);
#pragma warning disable NUnit2045 // The lookup must succeed before dereferencing the returned value.
                Assert.That(found, Is.True);
#pragma warning restore NUnit2045
                Assert.That(account.Balance, Is.EqualTo((UInt256)77));
            }))
            .SetName("TryGetAccount_RecordsAccountRead");
    }

    [TestCaseSource(nameof(ReadRecordsAccountReadCases))]
    public void ReadOp_RecordsAccountRead(Action<IWorldState> setup, Action<TracedAccessWorldState> readAndAssert)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(setup);
        using (scope)
        {
            using (Assert.EnterMultipleScope())
            {
                readAndAssert(tws);
                Assert.That(tws.GetGeneratingBlockAccessList()!.HasAccount(TestItem.AddressA), Is.True);
            }
        }
    }

    [TestCase(200u, 5u, 1, 1, TestName = "NonZeroBalanceAndNonce")]
    [TestCase(0u, 0u, 0, 0, TestName = "ZeroBalanceAndNonce_OnlyAccountRead")]
    public void CreateAccount_RecordsChanges(
        uint balance, uint nonce, int expectedBalChanges, int expectedNonceChanges)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState();
        using (scope)
        {
            tws.CreateAccount(TestItem.AddressA, balance, nonce);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.BalanceChange is null ? 0 : 1, Is.EqualTo(expectedBalChanges));
                Assert.That(ac.NonceChange is null ? 0 : 1, Is.EqualTo(expectedNonceChanges));
            }

            if (expectedBalChanges > 0)
            {
                Assert.That(ac!.BalanceChange!.Value.Value, Is.EqualTo((UInt256)balance));
            }
            if (expectedNonceChanges > 0)
            {
                Assert.That(ac!.NonceChange!.Value.Value, Is.EqualTo(nonce));
            }
        }
    }

    [Test]
    public void DeleteAccount_RecordsBalanceZeroed()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 50));
        using (scope)
        {
            tws.DeleteAccount(TestItem.AddressA);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            Assert.That(ac, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac!.BalanceChange, Is.Not.Null);
                Assert.That(ac.BalanceChange!.Value.Value, Is.EqualTo(UInt256.Zero));
            }
        }
    }

    [Test]
    public void AddAccountRead_AddsAccountToBAL()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            tws.AddAccountRead(TestItem.AddressA);

            Assert.That(tws.GetGeneratingBlockAccessList()!.HasAccount(TestItem.AddressA), Is.True);
            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac!.BalanceChange, Is.Null);
                Assert.That(ac.NonceChange, Is.Null);
            }
        }
    }

    [Test]
    public void TakeSnapshot_Restore_RollsBackBalanceChange()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 100));
        using (scope)
        {
            Snapshot snap = tws.TakeSnapshot();
            tws.AddToBalance(TestItem.AddressA, 50, Spec, out _);

            Assert.That(tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA)!
                .BalanceChange, Is.Not.Null);

            tws.Restore(snap);

            // Balance change must be rolled back by the snapshot restore.
            Assert.That(tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA)!
                .BalanceChange, Is.Null);
        }
    }

    [Test]
    public void SubtractFromBalance_DoesNotRecordSystemUserZeroChange()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState();
        using (scope)
        {
            tws.SubtractFromBalance(Address.SystemUser, 0u, Spec, out _);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(Address.SystemUser);
            Assert.That(ac, Is.Null);
        }
    }

    /// <summary>A zero-balance operation on <see cref="Address.SystemUser"/> that would create its BAL entry.</summary>
    public enum SystemUserTouch { AddToBalance, AddToBalanceAndCreateIfNotExists, CreateAccount, CreateAccountIfNotExists }

    [Test]
    public void Zero_balance_touch_of_system_user_recorded_only_outside_suppression(
        [Values] bool suppressed, [Values] SystemUserTouch touch)
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(Address.SystemUser, 0));
        using (scope)
        {
            using IDisposable? systemAccountReadSuppression = suppressed ? tws.BeginSystemAccountReadSuppression() : null;

            switch (touch)
            {
                case SystemUserTouch.AddToBalance:
                    tws.AddToBalance(Address.SystemUser, 0u, Spec, out _);
                    break;
                case SystemUserTouch.AddToBalanceAndCreateIfNotExists:
                    tws.AddToBalanceAndCreateIfNotExists(Address.SystemUser, 0u, Spec, out _);
                    break;
                case SystemUserTouch.CreateAccount:
                    tws.CreateAccount(Address.SystemUser, 0u);
                    break;
                case SystemUserTouch.CreateAccountIfNotExists:
                    tws.CreateAccountIfNotExists(Address.SystemUser, 0u);
                    break;
            }

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(Address.SystemUser);
            Assert.That(ac, suppressed ? Is.Null : Is.Not.Null);
        }
    }

    // Repeated same-tx balance/nonce/code/storage writes must reuse the BAL-recorded value as
    // their "old" baseline (not the inner state) and collapse to a single entry at this index.

    [Test]
    public void RepeatedBalanceChanges_SameTx_UsesLatestBalValue()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 1000));
        using (scope)
        {
            tws.AddToBalance(TestItem.AddressA, 100, Spec, out UInt256 oldBalance1);
            tws.AddToBalance(TestItem.AddressA, 100, Spec, out UInt256 oldBalance2);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(oldBalance1, Is.EqualTo((UInt256)1000), "first old balance from inner state");
                Assert.That(oldBalance2, Is.EqualTo((UInt256)1100), "second old balance from BAL, not inner");
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.BalanceChange, Is.Not.Null);
                Assert.That(ac.BalanceChange!.Value.Value, Is.EqualTo((UInt256)1200));
            }
        }
    }

    [Test]
    public void RepeatedNonceChanges_SameTx_UsesLatestNonceValue()
    {
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            tws.IncrementNonce(TestItem.AddressA, 1, out ulong oldNonce1);
            tws.IncrementNonce(TestItem.AddressA, 1, out ulong oldNonce2);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(oldNonce1, Is.EqualTo(0UL), "first old nonce from inner");
                Assert.That(oldNonce2, Is.EqualTo(1UL), "second old nonce from BAL");
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.NonceChange, Is.Not.Null);
                Assert.That(ac.NonceChange!.Value.Value, Is.EqualTo(2ul));
            }
        }
    }

    [Test]
    public void RepeatedCodeChanges_SameTx_UsesLatestCode()
    {
        byte[] code1 = [0x60, 0x01];
        byte[] code2 = [0x60, 0x02];
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            tws.InsertCode(TestItem.AddressA, ValueKeccak.Compute(code1), code1, Spec);
            tws.InsertCode(TestItem.AddressA, ValueKeccak.Compute(code2), code2, Spec);

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.CodeChange, Is.Not.Null);
                Assert.That(ac.CodeChange!.Value.Code, Is.EqualTo(code2));
            }
        }
    }

    [Test]
    public void RepeatedStorageWrites_SameTx_UsesLatestValue([Values(0, 64)] int additionalSlots)
    {

        StorageCell cell = new(TestItem.AddressA, 1);
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
            ws.CreateAccount(TestItem.AddressA, 0));
        using (scope)
        {
            tws.Set(cell, new UInt256((ReadOnlySpan<byte>)[0x01], isBigEndian: true));
            tws.Get(cell, out UInt256 storageValue1);
            Assert.That(storageValue1, Is.EqualTo(UInt256.One));
            for (int i = 0; i < additionalSlots; i++)
            {
                tws.Set(new StorageCell(cell.Address, (UInt256)(i + 2)), UInt256.MaxValue);
            }
            tws.Get(cell, out UInt256 valueAfterGrowth);
            Assert.That(valueAfterGrowth, Is.EqualTo(UInt256.One));
            tws.Set(cell, new UInt256((ReadOnlySpan<byte>)[0x02], isBigEndian: true));
            tws.Get(cell, out UInt256 storageValue2);
            Assert.That(storageValue2, Is.EqualTo((UInt256)2));

            AccountChangesAtIndex? ac = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ac, Is.Not.Null);
                Assert.That(ac!.StorageChangeCount, Is.EqualTo(additionalSlots + 1));
                Assert.That(ac.StorageChanges.TryGetValue((UInt256)1, out StorageChange change), Is.True);
                Assert.That(change.Value, Is.EqualTo((UInt256)2));
            }
        }
    }

    [Test]
    public void Reverted_write_after_a_storage_clear_leaves_the_slot_cleared()
    {
        StorageCell cell = new(TestItem.AddressA, 1);
        (TracedAccessWorldState tws, IDisposable scope) = CreateTracingState(ws =>
        {
            ws.CreateAccount(TestItem.AddressA, 0);
            ws.Set(cell, (UInt256)0x16);
        });
        using (scope)
        {
            tws.ClearStorage(TestItem.AddressA);
            Snapshot snapshot = tws.TakeSnapshot();
            tws.Set(cell, (UInt256)7);
            tws.Restore(snapshot);

            tws.Get(cell, out UInt256 value);
            AccountChangesAtIndex changes = tws.GetGeneratingBlockAccessList()!.GetAccountChanges(TestItem.AddressA)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(value, Is.EqualTo(UInt256.Zero));
                Assert.That(changes.TryGetPreTxStorage(cell.Index, out _), Is.False, "A reverted write must not leave a write-back.");
            }
        }
    }
}
