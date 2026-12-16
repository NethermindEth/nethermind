// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.IO;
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
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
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
    private static readonly StorageCell ReadOnlySlot = new(Contract, 3);
    // Each field distinct, so a field the takeover drops or swaps shows.
    private static readonly GasConsumed Gas = new(SpentGas: 70, OperationGas: 65, BlockGas: 80, BlockStateGas: 12);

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
        // The run's gas differs from the block's, so the sender ends at another balance.
        OtherBalance,
        SenderWithCode,
        SecondTransaction,
        // A failure other than an undeclared access is not a run that does not hold.
        ParentReadFails,
    }

    [Test]
    public void Takes_over_only_a_run_that_holds_at_its_index([Values] Case scenario)
    {
        UInt256 slotInParent = scenario == Case.StaleRead ? 6u : 5u;
        ulong nonceInParent = scenario == Case.StaleNonce ? 1ul : 0ul;
        UInt256 slotInList = scenario == Case.OtherWrite ? 8u : 7u;
        UInt256 senderBalanceInList = scenario == Case.OtherBalance ? 899u : 900u;
        uint balIndex = scenario == Case.SecondTransaction ? 2u : 1u;

        IWorldState parent = TestWorldStateFactory.CreateForTest();
        Hash256 stateRoot;
        using (parent.BeginScope(IWorldState.PreGenesis))
        {
            parent.CreateAccount(Sender, 1000, nonceInParent);
            parent.CreateAccount(Contract, 1);
            parent.Set(Slot, slotInParent);
            parent.Set(ReadOnlySlot, 9);
            if (scenario == Case.SenderWithCode) parent.InsertCode(Sender, Keccak.Compute([0x00]), new byte[] { 0x00 }, Spec, isGenesis: true);
            parent.Commit(Spec, isGenesis: true);
            parent.CommitTree(0);
            stateRoot = parent.StateRoot;
        }

        BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(0).TestObject;
        Transaction tx = Build.A.Transaction.WithNonce(0).WithSenderAddress(Sender).WithTo(Contract).WithGasLimit(100_000).TestObject;
        // A transaction the list records no change for, so the run under test is at the second index.
        Transaction[] transactions = scenario == Case.SecondTransaction
            ? [Build.A.Transaction.WithNonce(0).WithSenderAddress(TestItem.AddressD).WithTo(TestItem.AddressD).TestObject, tx]
            : [tx];

        ReadOnlyAccountChanges contract = new(Contract,
            [new ReadOnlySlotChanges(Slot.Index, [new StorageChange(balIndex, slotInList)])], [ReadOnlySlot.Index],
            scenario is Case.ExtraChangeInList or Case.SlotWrittenTwiceWithExtraChangeInList ? [new BalanceChange(balIndex, 2)] : [], [], []);
        ReadOnlyAccountChanges sender = new(Sender, [], [], [new BalanceChange(balIndex, senderBalanceInList)], [new NonceChange(balIndex, 1)], []);
        ReadOnlyAccountChanges coinbase = new(Coinbase, [], [], [new BalanceChange(balIndex, 30)], [], []);
        ReadOnlyAccountChanges[] accounts = [sender, contract, coinbase];
        Array.Sort(accounts, static (left, right) => left.Address.CompareTo(right.Address));
        ReadOnlyBlockAccessList blockAccessList = new(accounts, accounts.Length);
        Block block = Build.A.Block
            .WithHeader(Build.A.BlockHeader.WithParent(baseBlock).WithGasLimit(30_000_000).WithBeneficiary(Coinbase).TestObject)
            .WithTransactions(transactions)
            .WithBlockAccessList(blockAccessList)
            .TestObject;

        using IDisposable scope = parent.BeginScope(baseBlock);
        using BalReadStoragePlan plan = new(blockAccessList);
        BalReadCoverage coverage = plan.CreateCoverage();
        coverage.StartSlice();
        BlockAccessListBasedWorldState balState = new(parent, LimboLogs.Instance);
        balState.SetBlockAccessIndex(balIndex);
        balState.Setup(block, coverage);
        balState.SetParentReader(scenario == Case.ParentReadFails ? new FailingParentReader(parent) : parent);
        TracedAccessWorldState traced = new(balState, parallel: true) { ReadCoverage = coverage };
        BlockAccessListAtIndex slice = new() { Index = balIndex };
        traced.SetGeneratingBlockAccessList(slice);

        TransactionFootprint run = Run(tx, scenario);
        BalFootprints footprints = new(block, scenario == Case.SecondTransaction ? [null, run] : [run]);
        ITransactionProcessor inner = Substitute.For<ITransactionProcessor>();
        inner.Process(tx, Arg.Any<ITxTracer>(), ExecutionOptions.Commit).Returns(TransactionResult.Ok);
        BalFootprintTransactionProcessor processor = new(inner, traced, () => footprints, LimboLogs.Instance);
        processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));

        BlockReceiptsTracer tracer = new();
        tracer.StartNewBlockTrace(block);
        tracer.StartNewTxTrace(tx);
        if (scenario == Case.ParentReadFails)
        {
            Assert.That(() => processor.Process(tx, tracer, ExecutionOptions.Commit), Throws.InstanceOf<IOException>());
            return;
        }

        TransactionResult result = processor.Process(tx, tracer, ExecutionOptions.Commit);
        tracer.EndTxTrace();

        bool takenOver = scenario is Case.Holds or Case.SecondTransaction;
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
                Assert.That(tracer.TxReceipts[0].BlockGasUsed, Is.EqualTo(Gas.BlockGas), "receipt block gas");
                Assert.That(tracer.TxReceipts[0].StorageGasUsed, Is.EqualTo(Gas.BlockStateGas), "receipt state gas");
                Assert.That(tracer.BlockStateGasUsed, Is.EqualTo(Gas.BlockStateGas), "block state gas");
                Assert.That(tx.SpentGas, Is.EqualTo(Gas.SpentGas), "spent gas");
                Assert.That(tx.BlockGasUsed, Is.EqualTo(Gas.BlockGas), "block gas");
                Assert.That(plan.TryFindUncovered(out _), Is.False, "the replayed reads cover the declared read");
            }
            else
            {
                // A check that does not hold records nothing, so execution starts from an empty slice.
                Assert.That(slice.AccountCount, Is.Zero, "slice");
                // The run is checked before its reads are replayed, so a read only the run made marks nothing.
                Assert.That(coverage.ChargeableReadCount, Is.Zero, "coverage");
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

        TransactionFootprint? adapted = recorded.AdaptTo(block, Spec, out int count)?[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapted, outOfGas ? Is.Null : Is.Not.Null);
            Assert.That(count, Is.EqualTo(outOfGas ? 0 : 1));
        }
    }

    private static TransactionFootprint Run(Transaction tx, Case scenario, Address? feeRecipient = null, EvmExceptionType exception = EvmExceptionType.None)
    {
        AccountPrecondition senderRead = new() { Address = Sender, Fields = AccountFields.Nonce, Nonce = 0 };
        AccountPrecondition[] accounts = scenario == Case.UndeclaredAccountRead
            ? [senderRead, new AccountPrecondition { Address = TestItem.AddressD, Fields = AccountFields.Existence, Exists = false }]
            : [senderRead];
        // The declared read-only slot is read first, so a replay of a run that does not hold would mark it.
        SlotPrecondition readOnly = new() { Cell = ReadOnlySlot, Value = 9, Read = true };
        SlotPrecondition[] slots = scenario == Case.UndeclaredSlotRead
            ? [readOnly, new SlotPrecondition { Cell = Slot, Value = 5, Read = true }, new SlotPrecondition { Cell = UndeclaredSlot, Value = 0, Read = true }]
            : [readOnly, new SlotPrecondition { Cell = Slot, Value = 5, Read = true }];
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

    private sealed class FailingParentReader(IWorldState state) : WorldStateDecorator(state)
    {
        public override ref readonly ValueHash256 GetCodeHash(Address address) => throw new IOException("The parent state cannot be read.");
    }

    private static StateEffect AccountEffect(EffectKind kind, Address address, UInt256 value = default, ulong nonce = 0)
    {
        StateEffect effect = new() { Kind = kind, Cell = new StorageCell(address, default), Value = value };
        if (nonce != 0) effect.Nonce = nonce;
        return effect;
    }
}

/// <summary>Runs recorded the way the mempool pass records them, under a spec with block access lists.</summary>
[TestFixtureSource(nameof(Specs))]
public class BalFootprintRecordingTests(IReleaseSpec spec) : PrewarmerHandoffTestBase(spec)
{
    private static readonly IReleaseSpec[] Specs = [Amsterdam.Instance, new OverridableReleaseSpec(Amsterdam.Instance) { IsEip8151Enabled = true }];

    /// <summary>Logs whether its ecRecover call of the block's coinbase signature succeeds, given gas for a warm recovery only.</summary>
    private static readonly Address CoinbaseRecoverer = new("0x00000000000000000000000000000000004e4d20");

    /// <remarks>The ecRecover base cost, then the EIP-8151 warm access and code read of the recovered account.</remarks>
    private const long WarmRecoveryGas = 3000 + 2 * (long)GasCostOf.WarmStateRead;

    protected override void DeployGenesis(IWorldState worldState)
    {
        byte[] code = Prepare.EvmCode
            .StoreDataInMemory(0, RecoveryInput(TestItem.PrivateKeyF))
            .PushData(32).PushData(128).PushData(128).PushData(0)
            .PushData(PrecompiledAddresses.ECRecover)
            .PushData(WarmRecoveryGas)
            .Op(Instruction.STATICCALL)
            .PushData(0).Op(Instruction.MSTORE)
            .PushData(32).PushData(0).Op(Instruction.LOG0)
            .Op(Instruction.STOP)
            .Done;
        worldState.CreateAccount(CoinbaseRecoverer, 0);
        worldState.InsertCode(CoinbaseRecoverer, Keccak.Compute(code), code, Spec);
    }

    /// <summary>
    /// The processor sets the sender's nonce, together with the deferred gas debit, rather than incrementing it, so every
    /// run carries a nonce set.
    /// </summary>
    [Test]
    public void A_recorded_run_has_only_effects_the_check_takes([Values] bool call)
    {
        Transaction tx = Transaction(call);
        TransactionFootprint footprint = Record(tx, BuildBlock(tx).Header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(footprint.Effects.ToArray(), Has.Some.Matches<StateEffect>(effect => effect.Kind == EffectKind.SetNonce && effect.Address == TestItem.AddressA));
            Assert.That(BalFootprints.NonReplayableEffect(footprint), Is.Null);
        }
    }

    /// <summary>
    /// A run recorded on a predicted header, adapted to a block whose access list ordinary execution built, and taken
    /// over at its index, leaves the slice, receipt and gas that executing the transaction there leaves.
    /// </summary>
    [Test]
    public void A_recorded_run_taken_over_matches_execution_at_its_index([Values] bool call)
    {
        Transaction tx = Transaction(call);
        Block block = BuildBlock(tx);
        MempoolFootprints recorded = new(Parent);
        BlockHeader predicted = block.Header.Clone();
        predicted.Beneficiary = recorded.Coinbase;
        recorded.Record(Record(tx, predicted), predicted, Spec);

        block.BlockAccessList = ListOfExecution(block);
        TransactionFootprint?[]? adapted = recorded.AdaptTo(block, Spec, out int count);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.EqualTo(1), "the run holds in the block");
            Assert.That(adapted?[0]?.Result.EvmExceptionType, Is.EqualTo(EvmExceptionType.None), "the run succeeded");
        }

        BalFootprints footprints = new(block, adapted!);

        ITransactionProcessor unused = Substitute.For<ITransactionProcessor>();
        Slice executed = ExecuteAtIndex(block, static (processor, _) => processor);
        Slice reused = ExecuteAtIndex(block, (_, traced) => new BalFootprintTransactionProcessor(unused, traced, () => footprints, LimboLogs.Instance));

        unused.DidNotReceiveWithAnyArgs().Process(null!, null!, default);
        AssertSameReceipts([reused.Receipt], [executed.Receipt]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reused.Result, Is.EqualTo(executed.Result), "result");
            Assert.That(reused.Changes, Is.EqualTo(executed.Changes), "slice");
            Assert.That(reused.Receipt.BlockGasUsed, Is.EqualTo(executed.Receipt.BlockGasUsed), "receipt block gas");
            Assert.That(reused.Receipt.StorageGasUsed, Is.EqualTo(executed.Receipt.StorageGasUsed), "receipt state gas");
            Assert.That(reused.SpentGas, Is.EqualTo(executed.SpentGas), "spent gas");
            Assert.That(reused.BlockGasUsed, Is.EqualTo(executed.BlockGasUsed), "block gas");
        }
    }

    /// <summary>
    /// Under EIP-8151 the recovery of the block's coinbase signature pays a warm access in the block, but a cold one in
    /// the mempool run, which recorded another coinbase. The run spends the same gas and changes the same state, and only
    /// its log differs, so it must not be taken over.
    /// </summary>
    [Test]
    public void A_run_whose_recovery_ran_out_of_gas_on_a_cold_coinbase_is_not_taken_over()
    {
        Transaction tx = Call(TestItem.PrivateKeyA, 0, CoinbaseRecoverer, gasLimit: 1_000_000);
        Block block = BuildBlock(tx);
        MempoolFootprints recorded = new(Parent);
        BlockHeader predicted = block.Header.Clone();
        predicted.Beneficiary = recorded.Coinbase;
        recorded.Record(Record(tx, predicted), predicted, Spec);

        block.BlockAccessList = ListOfExecution(block);
        TransactionFootprint?[]? adapted = recorded.AdaptTo(block, Spec, out int count);
        BalFootprints? footprints = adapted is null ? null : new BalFootprints(block, adapted);

        Slice executed = ExecuteAtIndex(block, static (processor, _) => processor);
        Slice reused = ExecuteAtIndex(block, (processor, traced) => new BalFootprintTransactionProcessor(processor, traced, () => footprints, LimboLogs.Instance));

        AssertSameReceipts([reused.Receipt], [executed.Receipt]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed.Receipt.Logs![0].Data[^1], Is.EqualTo((byte)1), "the block's warm coinbase lets the recovery succeed");
            Assert.That(count, Is.EqualTo(Spec.IsEip8151Enabled ? 0 : 1), "adapted runs");
            Assert.That(reused.Changes, Is.EqualTo(executed.Changes), "slice");
        }
    }

    private static byte[] RecoveryInput(PrivateKey key)
    {
        ValueHash256 message = ValueKeccak.Compute("EIP-8151"u8);
        Signature signature = new Ecdsa().Sign(key, in message);
        byte[] input = new byte[128];
        message.Bytes.CopyTo(input);
        input[63] = (byte)signature.V;
        signature.Bytes.CopyTo(input.AsSpan(64));
        return input;
    }

    private sealed record Slice(TransactionResult Result, byte[] Changes, TxReceipt Receipt, ulong SpentGas, ulong BlockGasUsed);

    private Transaction Transaction(bool call) => call
        // Enough gas for the EIP-8037 state gas of the counter's first write.
        ? Call(TestItem.PrivateKeyA, 0, Counter, gasLimit: 1_000_000)
        : Transfer(TestItem.PrivateKeyA, 0, TestItem.AddressB, 1.Wei);

    private TransactionFootprint Record(Transaction tx, BlockHeader header)
    {
        using IPrewarmerEnv env = ProcessingScope.Resolve<PrewarmerEnvFactory>().Create(ProcessingScope.Resolve<PreBlockCaches>());
        Assert.That(env.TryBuild(Parent, out IReadOnlyTxProcessingScope? built), Is.True, "the env opens the parent's state");
        using IReadOnlyTxProcessingScope scope = built!;
        FootprintRecorder recorder = env.Recorder!;
        recorder.Start(new Progress(), txIndex: 0, CancellationToken.None);
        scope.TransactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        TransactionResult result = scope.TransactionProcessor.Process(tx, recorder.Outcome,
            ExecutionOptions.Warmup | ExecutionOptions.SkipValidation | ExecutionOptions.StrictWarmup);
        TransactionFootprint? footprint = recorder.Finish(tx, in result);
        recorder.Stop();
        Assert.That(footprint, Is.Not.Null, "the run is recorded");
        return footprint!;
    }

    private BalTxProcessorFactory ProcessorFactory() =>
        new(ProcessingScope.Resolve<IBlockhashProvider>(), ProcessingScope.Resolve<ISpecProvider>(), LimboLogs.Instance);

    /// <summary>The access list of the block's single transaction, as ordinary execution generates it.</summary>
    private ReadOnlyBlockAccessList ListOfExecution(Block block)
    {
        IWorldState worldState = ProcessingScope.Resolve<IWorldState>();
        using IDisposable scope = worldState.BeginScope(Parent);
        TracedAccessWorldState traced = new(worldState, parallel: false);
        BlockAccessListAtIndex slice = new() { Index = 1 };
        traced.SetGeneratingBlockAccessList(slice);
        (ITransactionProcessor processor, _, IDisposable virtualMachine) = ProcessorFactory().Create(traced, parallel: false);
        using (virtualMachine)
        {
            processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
            Assert.That((bool)processor.Process(block.Transactions[0], NullTxTracer.Instance, ExecutionOptions.Commit), Is.True, "execution");
        }

        return BlockAccessListDecoder.Instance.Decode(Encode(slice))!;
    }

    /// <summary>Executes the block's single transaction at its index on the block's access list, as a parallel worker does.</summary>
    private Slice ExecuteAtIndex(Block block, Func<ITransactionProcessor, TracedAccessWorldState, ITransactionProcessor> wrap)
    {
        IWorldState worldState = ProcessingScope.Resolve<IWorldState>();
        using IDisposable scope = worldState.BeginScope(Parent);
        BlockAccessListBasedWorldState balState = new(worldState, LimboLogs.Instance);
        balState.SetBlockAccessIndex(1);
        balState.Setup(block, null);
        balState.SetParentReader(worldState);
        TracedAccessWorldState traced = new(balState, parallel: true);
        BlockAccessListAtIndex slice = new() { Index = 1 };
        traced.SetGeneratingBlockAccessList(slice);
        (ITransactionProcessor inner, _, IDisposable virtualMachine) = ProcessorFactory().Create(traced, parallel: true);
        using (virtualMachine)
        {
            ITransactionProcessor processor = wrap(inner, traced);
            processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
            Transaction tx = block.Transactions[0];
            BlockReceiptsTracer tracer = new();
            tracer.StartNewBlockTrace(block);
            tracer.StartNewTxTrace(tx);
            TransactionResult result = processor.Process(tx, tracer, ExecutionOptions.Commit);
            tracer.EndTxTrace();
            return new Slice(result, Encode(slice), tracer.TxReceipts[0], tx.SpentGas, tx.BlockGasUsed);
        }
    }

    private static byte[] Encode(BlockAccessListAtIndex slice)
    {
        GeneratedBlockAccessList list = new();
        list.Merge(slice);
        return BlockAccessListDecoder.EncodeToBytes(list);
    }

    private sealed class Progress : IBlockProcessingProgress
    {
        public int MainThreadTxIndex { get; set; } = -1;
    }
}
