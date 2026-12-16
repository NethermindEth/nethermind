// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Threading;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
public class BalFootprintTransactionProcessorTests
{
    private static readonly IReleaseSpec Spec = Amsterdam.Instance;
    private static readonly Address Sender = TestItem.AddressA;
    private static readonly Address Contract = TestItem.AddressB;
    private static readonly Address Coinbase = TestItem.AddressC;
    private static readonly StorageCell Slot = new(Contract, 1);
    private static readonly StorageCell UndeclaredSlot = new(Contract, 2);
    private static readonly GasConsumed Gas = new(70, 70);

    public enum Case
    {
        Holds,
        StaleRead,
        StaleNonce,
        OtherWrite,
        ExtraChangeInList,
        UndeclaredSlotRead,
        UndeclaredAccountRead,
        // Two writes of one slot are one change, so they do not make up for a change only the list holds.
        SlotWrittenTwiceWithExtraChangeInList,
    }

    [Test]
    public void Takes_over_only_a_run_that_holds_at_its_index([Values] Case scenario)
    {
        UInt256 slotInParent = scenario == Case.StaleRead ? 6u : 5u;
        ulong nonceInParent = scenario == Case.StaleNonce ? 1ul : 0ul;
        UInt256 slotInList = scenario == Case.OtherWrite ? 8u : 7u;

        IWorldState parent = TestWorldStateFactory.CreateForTest();
        Hash256 stateRoot;
        using (parent.BeginScope(IWorldState.PreGenesis))
        {
            parent.CreateAccount(Sender, 1000, nonceInParent);
            parent.CreateAccount(Contract, 1);
            parent.Set(Slot, slotInParent);
            parent.Commit(Spec, isGenesis: true);
            parent.CommitTree(0);
            stateRoot = parent.StateRoot;
        }

        BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(0).TestObject;
        Transaction tx = Build.A.Transaction.WithNonce(0).WithSenderAddress(Sender).WithTo(Contract).WithGasLimit(100_000).TestObject;

        ReadOnlyAccountChanges contract = new(Contract,
            [new ReadOnlySlotChanges(Slot.Index, [new StorageChange(1, slotInList)])], [],
            scenario is Case.ExtraChangeInList or Case.SlotWrittenTwiceWithExtraChangeInList ? [new BalanceChange(1, 2)] : [], [], []);
        ReadOnlyAccountChanges sender = new(Sender, [], [], [new BalanceChange(1, 900)], [new NonceChange(1, 1)], []);
        ReadOnlyAccountChanges coinbase = new(Coinbase, [], [], [new BalanceChange(1, 30)], [], []);
        ReadOnlyAccountChanges[] accounts = [sender, contract, coinbase];
        Array.Sort(accounts, static (left, right) => left.Address.CompareTo(right.Address));
        Block block = Build.A.Block
            .WithHeader(Build.A.BlockHeader.WithParent(baseBlock).WithGasLimit(30_000_000).WithBeneficiary(Coinbase).TestObject)
            .WithTransactions(tx)
            .WithBlockAccessList(new ReadOnlyBlockAccessList(accounts, accounts.Length))
            .TestObject;

        using IDisposable scope = parent.BeginScope(baseBlock);
        BlockAccessListBasedWorldState balState = new(parent, LimboLogs.Instance);
        balState.SetBlockAccessIndex(1);
        balState.Setup(block, null);
        balState.SetParentReader(parent);
        TracedAccessWorldState traced = new(balState, parallel: true);
        BlockAccessListAtIndex slice = new() { Index = 1 };
        traced.SetGeneratingBlockAccessList(slice);

        BalFootprints footprints = new(block, [Run(tx, scenario)]);
        ITransactionProcessor inner = Substitute.For<ITransactionProcessor>();
        inner.Process(tx, Arg.Any<ITxTracer>(), ExecutionOptions.Commit).Returns(TransactionResult.Ok);
        BalFootprintTransactionProcessor processor = new(inner, traced, () => footprints, LimboLogs.Instance);
        processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));

        BlockReceiptsTracer tracer = new();
        tracer.StartNewBlockTrace(block);
        tracer.StartNewTxTrace(tx);
        TransactionResult result = processor.Process(tx, tracer, ExecutionOptions.Commit);
        tracer.EndTxTrace();

        bool takenOver = scenario == Case.Holds;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result, Is.True);
            inner.Received(takenOver ? 0 : 1).Process(tx, Arg.Any<ITxTracer>(), ExecutionOptions.Commit);
            if (takenOver)
            {
                Assert.That(slice.GetAccountChanges(Sender)?.NonceChange?.Value, Is.EqualTo(1ul), "sender nonce");
                Assert.That(slice.GetAccountChanges(Sender)?.BalanceChange?.Value, Is.EqualTo((UInt256)900), "sender balance");
                Assert.That(slice.GetAccountChanges(Coinbase)?.BalanceChange?.Value, Is.EqualTo((UInt256)30), "coinbase balance");
                Assert.That(slice.GetAccountChanges(Contract)?.StorageChanges[Slot.Index].Value, Is.EqualTo((UInt256)7), "slot");
                Assert.That(tracer.TxReceipts[0].GasUsed, Is.EqualTo(Gas.SpentGas), "receipt gas");
                Assert.That(tx.BlockGasUsed, Is.EqualTo(Gas.EffectiveBlockGas), "block gas");
            }
            else
            {
                // A check that does not hold records nothing, so execution starts from an empty slice.
                Assert.That(slice.AccountCount, Is.Zero, "slice");
            }
        }
    }

    [Test]
    public void Parallel_execution_builds_its_processors_through_the_reuse_factory_when_enabled([Values] bool enabled)
    {
        BlocksConfig blocksConfig = new() { PreWarming = PreWarmMode.Block, PreWarmHandoff = true, BalFootprintReuse = enabled };
        using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule(blocksConfig)).Build();
        IMainProcessingModule[] mainModules = container.Resolve<IMainProcessingModule[]>();
        using ILifetimeScope processingScope = container.BeginLifetimeScope(b => b.AddModule(mainModules));

        Assert.That(processingScope.Resolve<ITransactionProcessorFactory>() is BalFootprintTransactionProcessorFactory, Is.EqualTo(enabled));
    }

    [Test]
    public void A_mempool_run_that_ran_out_of_gas_is_not_adapted([Values] bool outOfGas)
    {
        BlockHeader head = Build.A.BlockHeader.WithNumber(0).TestObject;
        MempoolFootprints recorded = new(head);
        Transaction tx = Build.A.Transaction.WithNonce(0).WithTo(Contract).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block block = Build.A.Block.WithHeader(Build.A.BlockHeader.WithParent(head).WithBeneficiary(Coinbase).TestObject).WithTransactions(tx).TestObject;

        // An EIP-8037 top-level charge can run out of gas on a cold account that the block's coinbase makes warm,
        // and the VM does not mark that run.
        recorded.Record(Run(tx, Case.Holds, recorded.Coinbase, outOfGas ? EvmExceptionType.OutOfGas : EvmExceptionType.None), block.Header, Spec);

        Assert.That(recorded.AdaptTo(block, Spec)?[0], outOfGas ? Is.Null : Is.Not.Null);
    }

    private static TransactionFootprint Run(Transaction tx, Case scenario, Address? feeRecipient = null, EvmExceptionType exception = EvmExceptionType.None)
    {
        AccountPrecondition senderRead = new() { Address = Sender, Fields = AccountFields.Nonce, Nonce = 0 };
        AccountPrecondition[] accounts = scenario == Case.UndeclaredAccountRead
            ? [senderRead, new AccountPrecondition { Address = TestItem.AddressD, Fields = AccountFields.Existence, Exists = false }]
            : [senderRead];
        SlotPrecondition[] slots = scenario == Case.UndeclaredSlotRead
            ? [new SlotPrecondition { Cell = Slot, Value = 5, Read = true }, new SlotPrecondition { Cell = UndeclaredSlot, Value = 0, Read = true }]
            : [new SlotPrecondition { Cell = Slot, Value = 5, Read = true }];
        StateEffect[] effects =
        [
            // As the processor records it: the nonce is set, with the deferred gas debit.
            AccountEffect(EffectKind.SetNonce, Sender, nonce: 1),
            AccountEffect(EffectKind.SubtractFromBalance, Sender, value: 100),
            AccountEffect(EffectKind.AddToBalanceAndCreateIfNotExists, feeRecipient ?? Coinbase, value: 30),
            new StateEffect { Kind = EffectKind.SetStorage, Cell = Slot, Value = 7 },
        ];
        if (scenario == Case.SlotWrittenTwiceWithExtraChangeInList)
            effects = [.. effects, new StateEffect { Kind = EffectKind.SetStorage, Cell = Slot, Value = 7 }];

        FootprintReceipt receipt = new(true, Contract, in Gas, [], null);
        TransactionResult result = exception == EvmExceptionType.None ? TransactionResult.Ok : TransactionResult.EvmException(exception);
        return new TransactionFootprint(tx, accounts, slots, effects, in receipt, in result, default);
    }

    private static StateEffect AccountEffect(EffectKind kind, Address address, UInt256 value = default, ulong nonce = 0)
    {
        StateEffect effect = new() { Kind = kind, Cell = new StorageCell(address, default), Value = value };
        if (nonce != 0) effect.Nonce = nonce;
        return effect;
    }
}

/// <summary>Runs recorded the way the mempool pass records them, under a spec with block access lists.</summary>
public class BalFootprintRecordingTests() : PrewarmerHandoffTestBase(Amsterdam.Instance)
{
    /// <summary>
    /// The processor sets the sender's nonce, together with the deferred gas debit, rather than incrementing it, so every
    /// run carries a nonce set.
    /// </summary>
    [Test]
    public void A_recorded_run_has_only_effects_the_check_takes([Values] bool call)
    {
        Transaction tx = call
            ? Call(TestItem.PrivateKeyA, 0, Counter)
            : Transfer(TestItem.PrivateKeyA, 0, TestItem.AddressB, 1.Wei);
        using IPrewarmerEnv env = ProcessingScope.Resolve<PrewarmerEnvFactory>().Create(ProcessingScope.Resolve<PreBlockCaches>());
        Assert.That(env.TryBuild(Parent, out IReadOnlyTxProcessingScope? built), Is.True, "the env opens the parent's state");
        using IReadOnlyTxProcessingScope scope = built!;
        FootprintRecorder recorder = env.Recorder!;
        recorder.Start(new Progress(), txIndex: 0, CancellationToken.None);
        scope.TransactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(BuildBlock(tx).Header, Spec));
        TransactionResult result = scope.TransactionProcessor.Process(tx, recorder.Outcome,
            ExecutionOptions.Warmup | ExecutionOptions.SkipValidation | ExecutionOptions.StrictWarmup);
        TransactionFootprint? footprint = recorder.Finish(tx, in result);
        recorder.Stop();

        Assert.That(footprint, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(footprint!.Effects.ToArray(), Has.Some.Matches<StateEffect>(effect => effect.Kind == EffectKind.SetNonce && effect.Address == TestItem.AddressA));
            Assert.That(BalFootprints.NonReplayableEffect(footprint), Is.Null);
        }
    }

    private sealed class Progress : IBlockProcessingProgress
    {
        public int MainThreadTxIndex { get; set; } = -1;
    }
}
