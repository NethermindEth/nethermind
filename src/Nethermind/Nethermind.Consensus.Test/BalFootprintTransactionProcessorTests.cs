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
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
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
        MissingRun,
        UnreadNoOpWrite,
        BalanceThenNonce,
        StaleRead,
        StaleNonce,
        OtherWrite,
        ExtraChangeInList,
        UndeclaredSlotRead,
        UndeclaredAccountRead,
        // The run's gas differs from the block's, so the sender ends at another balance.
        OtherBalance,
        SenderWithCode,
        SecondTransaction,
        // A failure other than an undeclared access is not a run that does not hold.
        ParentReadFails,
        ReplayReadFails,
    }

    [Test]
    public void Takes_over_only_a_run_that_holds_at_its_index([Values] Case scenario)
    {
        bool unreadNoOp = scenario == Case.UnreadNoOpWrite;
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
            parent.CreateAccount(Contract, 1, scenario == Case.BalanceThenNonce ? 3ul : 0ul);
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
            unreadNoOp ? [] : [new ReadOnlySlotChanges(Slot.Index, [new StorageChange(balIndex, slotInList)])],
            unreadNoOp ? [Slot.Index, ReadOnlySlot.Index] : [ReadOnlySlot.Index],
            scenario is Case.ExtraChangeInList or Case.BalanceThenNonce ? [new BalanceChange(balIndex, 2)] : [],
            scenario == Case.BalanceThenNonce ? [new NonceChange(balIndex, 5)] : [], []);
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
        TestParentReader reader = new(parent, scenario);
        balState.SetParentReader(reader);
        TracedAccessWorldState traced = new(balState, parallel: true) { ReadCoverage = coverage };
        BlockAccessListAtIndex slice = new() { Index = balIndex };
        traced.SetGeneratingBlockAccessList(slice);

        TransactionFootprint? run = scenario == Case.MissingRun ? null : Run(tx, scenario);
        BalFootprints footprints = new(block, scenario == Case.SecondTransaction ? [null, run] : [run]);
        using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule(Spec)).Build();
        using BlockAccessListValidationIndex suggested = BlockAccessListValidationIndex.Build(blockAccessList, block.Header, transactions.Length, new());
        (ITransactionProcessor worker, _, IDisposable machine) = container.Resolve<BalTxProcessorFactory>().Create(traced, parallel: true);
        using IDisposable virtualMachine = machine;
        CountingProcessor inner = new(worker, intercept: true);
        BalFootprintTransactionProcessor processor = new(inner, traced, () => footprints, LimboLogs.Instance)
        {
            SuggestedValidationIndex = suggested
        };
        processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));

        BlockReceiptsTracer tracer = new();
        tracer.StartNewBlockTrace(block);
        tracer.StartNewTxTrace(tx);
        if (scenario is Case.ParentReadFails or Case.ReplayReadFails)
        {
            Assert.That(() => processor.Process(tx, tracer, ExecutionOptions.Commit), Throws.InstanceOf<IOException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(inner.Calls, Is.Zero);
                Assert.That(coverage.ChargeableReadCount, Is.EqualTo(scenario == Case.ReplayReadFails ? 1 : 0));
            }
            return;
        }

        TransactionResult result = processor.Process(tx, tracer, ExecutionOptions.Commit);
        tracer.EndTxTrace();

        bool takenOver = scenario is Case.Holds or Case.SecondTransaction or Case.UnreadNoOpWrite or Case.BalanceThenNonce;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result, Is.True);
            Assert.That(inner.Calls, Is.EqualTo(takenOver ? 0 : 1));
            if (takenOver)
            {
                Assert.That(slice.GetAccountChanges(Sender)?.NonceChange?.Value, Is.EqualTo(1ul), "sender nonce");
                Assert.That(slice.GetAccountChanges(Sender)?.BalanceChange?.Value, Is.EqualTo((UInt256)900), "sender balance");
                Assert.That(slice.GetAccountChanges(Coinbase)?.BalanceChange?.Value, Is.EqualTo((UInt256)30), "coinbase balance");
                if (scenario == Case.BalanceThenNonce)
                    Assert.That(slice.GetAccountChanges(Contract)?.NonceChange?.Value, Is.EqualTo(5ul), "contract nonce");
                if (unreadNoOp)
                    Assert.That(slice.GetAccountChanges(Contract)?.StorageChanges.Count, Is.Zero);
                else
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
                if (scenario == Case.OtherWrite)
                {
                    Assert.That(reader.SlotReads, Is.EqualTo(1), "the precondition already read the changed slot");
                    Assert.That(reader.CoinbaseNonceReads, Is.Zero, "the fee changes only the coinbase balance");
                }
                // The run is checked before its reads are replayed, so a read only the run made marks nothing.
                Assert.That(coverage.ChargeableReadCount, Is.Zero, "coverage");
            }
        }
    }

    [Test]
    public void Parallel_execution_builds_its_processors_through_the_reuse_factory_when_enabled([Values] bool enabled)
    {
        using IContainer container = MempoolBuilder(enabled).Build();
        IMainProcessingModule[] mainModules = container.Resolve<IMainProcessingModule[]>();
        using ILifetimeScope processingScope = container.BeginLifetimeScope(b => b.AddModule(mainModules));

        Assert.That(processingScope.Resolve<ITransactionProcessorFactory>() is BalFootprintTransactionProcessorFactory, Is.EqualTo(enabled));
    }

    [Test]
    public void A_custom_worker_factory_keeps_its_validation([Values] bool scoped)
    {
        ContainerBuilder builder = MempoolBuilder(enabled: true);
        if (!scoped) builder.AddSingleton<ITransactionProcessorFactory, CustomFactory>();
        using IContainer container = builder.Build();
        IMainProcessingModule[] modules = container.Resolve<IMainProcessingModule[]>();
        using ILifetimeScope processing = container.BeginLifetimeScope(b =>
        {
            if (scoped) b.AddScoped<ITransactionProcessorFactory, CustomFactory>();
            b.AddModule(modules);
        });

        Assert.That(processing.Resolve<ITransactionProcessorFactory>(), Is.TypeOf<CustomFactory>());
    }

    private static ContainerBuilder MempoolBuilder(bool enabled) => new ContainerBuilder()
        .AddModule(new TestNethermindModule(new BlocksConfig { BalFootprintReuse = enabled }))
        .Intercept<IBlocksConfig>(config => config.PreWarming = PreWarmMode.BlockAndMempool);

    private sealed class CustomFactory : TransactionProcessorFactory<EthereumGasPolicy>;

    public enum Adaptation { Valid, UnsupportedEffect, OutOfGas }

    [Test]
    [NonParallelizable]
    public void Only_eligible_mempool_runs_are_adapted([Values] Adaptation scenario)
    {
        BlockHeader head = Build.A.BlockHeader.WithNumber(0).TestObject;
        MempoolFootprints recorded = new(head);
        Transaction tx = Build.A.Transaction.WithNonce(0).WithTo(Contract).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block block = Build.A.Block.WithHeader(Build.A.BlockHeader.WithParent(head).WithBeneficiary(Coinbase).TestObject).WithTransactions(tx).TestObject;

        // An EIP-8037 top-level charge can run out of gas on a cold account that the block's coinbase makes warm,
        // and the VM does not mark that run.
        recorded.Record(Run(tx, Case.Holds, recorded.Coinbase, scenario), block.Header, Spec);

        long rejections = Blockchain.Metrics.BalFootprintRejections;
        TransactionFootprint? adapted = recorded.AdaptTo(block, Spec, LimboTraceLogger.Instance, out int count)?[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Blockchain.Metrics.BalFootprintRejections, Is.EqualTo(rejections), "adaptation is not a takeover attempt");
            Assert.That(adapted, scenario == Adaptation.Valid ? Is.Not.Null : Is.Null);
            Assert.That(count, Is.EqualTo(scenario == Adaptation.Valid ? 1 : 0));
        }
    }

    private static TransactionFootprint Run(Transaction tx, Case scenario, Address? feeRecipient = null, Adaptation adaptation = Adaptation.Valid)
    {
        AccountPrecondition senderRead = new() { Address = Sender, Fields = AccountFields.Nonce, Nonce = 0 };
        AccountPrecondition[] accounts = scenario == Case.UndeclaredAccountRead
            ? [senderRead, new AccountPrecondition { Address = TestItem.AddressD, Fields = AccountFields.Existence, Exists = false }]
            : [senderRead];
        // The declared read-only slot is read first, so a replay of a run that does not hold would mark it.
        SlotPrecondition readOnly = new() { Cell = ReadOnlySlot, Value = 9, Read = true };
        SlotPrecondition written = new() { Cell = Slot, Value = 5, Read = true };
        SlotPrecondition[] slots = scenario switch
        {
            Case.UnreadNoOpWrite => [readOnly],
            Case.UndeclaredSlotRead => [readOnly, written, new SlotPrecondition { Cell = UndeclaredSlot, Value = 0, Read = true }],
            _ => [readOnly, written]
        };
        StateEffect[] effects =
        [
            // As the processor records it: the nonce is set, with the deferred gas debit.
            AccountEffect(EffectKind.SetNonce, Sender, nonce: 1),
            AccountEffect(EffectKind.SubtractFromBalance, Sender, value: 100),
            AccountEffect(EffectKind.AddToBalanceAndCreateIfNotExists, feeRecipient ?? Coinbase, value: 30),
            new StateEffect
            {
                Kind = EffectKind.SetStorage, Cell = Slot,
                Value = scenario == Case.UnreadNoOpWrite ? 5u : 7u,
                ChangesReadSlot = scenario != Case.UnreadNoOpWrite
            },
        ];
        if (scenario == Case.BalanceThenNonce)
        {
            effects = [.. effects, AccountEffect(EffectKind.AddToBalance, Contract, value: 1),
                AccountEffect(EffectKind.IncrementNonce, Contract, nonce: 1), AccountEffect(EffectKind.IncrementNonce, Contract, nonce: 1)];
        }
        if (adaptation == Adaptation.UnsupportedEffect)
            effects = [.. effects, AccountEffect(EffectKind.DeleteAccount, Contract)];

        FootprintReceipt receipt = new(true, Contract, in Gas, [], null);
        TransactionResult result = adaptation == Adaptation.OutOfGas ? TransactionResult.EvmException(EvmExceptionType.OutOfGas) : TransactionResult.Ok;
        return new TransactionFootprint(tx, accounts, slots, effects, 1, in receipt, in result, default);
    }

    private sealed class TestParentReader(IWorldState state, Case scenario) : WorldStateDecorator(state)
    {
        private int _readOnlySlotReads;
        public int SlotReads { get; private set; }
        public int CoinbaseNonceReads { get; private set; }

        public override ulong GetNonce(Address address)
        {
            if (address == Coinbase) CoinbaseNonceReads++;
            return base.GetNonce(address);
        }

        public override ref readonly ValueHash256 GetCodeHash(Address address)
        {
            if (scenario == Case.ParentReadFails) throw new IOException("The parent state cannot be read.");
            return ref base.GetCodeHash(address);
        }

        public override void Get(in StorageCell cell, out UInt256 value)
        {
            if (cell.Equals(Slot)) SlotReads++;
            if (scenario == Case.ReplayReadFails && cell.Equals(ReadOnlySlot) && ++_readOnlySlotReads == 2) throw new IOException("The replay read failed.");
            base.Get(in cell, out value);
        }
    }

    private static StateEffect AccountEffect(EffectKind kind, Address address, UInt256 value = default, ulong nonce = 0)
    {
        StateEffect effect = new() { Kind = kind, Cell = new StorageCell(address, default), Value = value };
        if (nonce != 0) effect.Nonce = nonce;
        return effect;
    }

    [Test]
    public void Parallel_verify_rejects_undeclared_storage_read_after_pre_block_storage_wipe()
    {
        IWorldState parent = TestWorldStateFactory.CreateForTest();
        Hash256 stateRoot;
        using (parent.BeginScope(IWorldState.PreGenesis))
        {
            // Amsterdam spec-valid pre-block account: non-zero balance (not EIP-161 pruned), nonce == 0, empty code, HasStorage == true.
            parent.CreateAccount(Contract, 1, 0ul);
            parent.Set(Slot, 5u);
            parent.Set(ReadOnlySlot, 9u);
            parent.Commit(Spec, isGenesis: true);
            parent.CommitTree(0);
            stateRoot = parent.StateRoot;
        }

        BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(stateRoot).WithNumber(0).TestObject;
        // Suggested BAL declares ReadOnlySlot only; UndeclaredSlot is omitted.
        ReadOnlyAccountChanges contractChanges = new(Contract, [], [ReadOnlySlot.Index], [], [], []);
        ReadOnlyBlockAccessList blockAccessList = new([contractChanges], 1);
        Block block = Build.A.Block
            .WithHeader(Build.A.BlockHeader.WithParent(baseBlock).WithGasLimit(30_000_000).WithBeneficiary(Coinbase).TestObject)
            .WithBlockAccessList(blockAccessList)
            .TestObject;

        using IDisposable scope = parent.BeginScope(baseBlock);
        using BalReadStoragePlan plan = new(blockAccessList);
        BalReadCoverage coverage = plan.CreateCoverage();
        coverage.StartSlice();

        BlockAccessListBasedWorldState balState = new(parent, LimboLogs.Instance);
        balState.SetBlockAccessIndex(1);
        balState.Setup(block, coverage);
        balState.SetParentReader(parent);

        TracedAccessWorldState traced = new(balState, parallel: true) { ReadCoverage = coverage };
        BlockAccessListAtIndex slice = new() { Index = 1 };
        traced.SetGeneratingBlockAccessList(slice);

        // CREATE/CREATE2 onto the pre-block account marks PreBlockStorageWipe.Created.
        traced.ClearStorage(Contract);

        // Declared slot still reads wiped zero value cleanly; omitted slot must throw on both Get and GetOriginal.
        traced.Get(ReadOnlySlot, out UInt256 declaredValue);
        traced.GetOriginal(ReadOnlySlot, out UInt256 declaredOriginal);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(declaredValue, Is.EqualTo(UInt256.Zero));
            Assert.That(declaredOriginal, Is.EqualTo(UInt256.Zero));
            Assert.Throws<BlockAccessListBasedWorldState.InvalidBlockLevelAccessListException>(
                () => traced.Get(UndeclaredSlot, out _));
            Assert.Throws<BlockAccessListBasedWorldState.InvalidBlockLevelAccessListException>(
                () => traced.GetOriginal(UndeclaredSlot, out _));
        }
    }
}

file sealed class CountingProcessor(ITransactionProcessor inner, bool intercept = false) : ITransactionProcessor
{
    public int Calls { get; private set; }

    public TransactionResult Process(Transaction tx, ITxTracer tracer, ExecutionOptions options)
    {
        Calls++;
        // Synthetic footprints exercise rejection with an empty slice before execution can populate it.
        return intercept ? TransactionResult.Ok : inner.Process(tx, tracer, options);
    }

    public void SetBlockExecutionContext(BlockHeader header) => inner.SetBlockExecutionContext(header);
    public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(in context);
}

/// <summary>Runs recorded the way the mempool pass records them, under a spec with block access lists.</summary>
[TestFixtureSource(nameof(Specs))]
public class BalFootprintRecordingTests(IReleaseSpec spec) : PrewarmerHandoffTestBase(spec)
{
    private static readonly IReleaseSpec[] Specs = [Amsterdam.Instance, new OverridableReleaseSpec(Amsterdam.Instance) { IsEip8151Enabled = true }];

    /// <summary>Logs whether its ecRecover call of the block's coinbase signature succeeds, given gas for a warm recovery only.</summary>
    private static readonly Address CoinbaseRecoverer = new("0x00000000000000000000000000000000004e4d20");
    private static readonly Address DoubleWriter = new("0x00000000000000000000000000000000004e4d21");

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

        byte[] writes = Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.SSTORE)
            .PushData(2).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done;
        worldState.CreateAccount(DoubleWriter, 0);
        worldState.InsertCode(DoubleWriter, Keccak.Compute(writes), writes, Spec);
    }

    /// <summary>
    /// The processor sets the sender's nonce, together with the deferred gas debit, rather than incrementing it, so every
    /// run carries a nonce set.
    /// </summary>
    [Test]
    public void A_recorded_run_has_only_effects_the_check_takes([Values] bool call)
    {
        Transaction tx = Transaction(call);
        StateEffect[] effects = Record(tx, BuildBlock(tx).Header).Effects.ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(effects, Has.Some.Matches<StateEffect>(effect => effect.Kind == EffectKind.SetNonce && effect.Address == TestItem.AddressA));
            Assert.That(effects, Has.All.Matches<StateEffect>(effect => BalFootprints.IsReplayable(in effect)));
        }
    }

    [Test]
    [NonParallelizable]
    public void Parallel_worker_reuses_repeated_writes_without_batch_reads()
    {
        TearDown();
        Initialize(handoff: true, builder => builder.Intercept<IBlocksConfig>(config =>
        {
            config.PreWarming = PreWarmMode.BlockAndMempool;
            config.ParallelExecutionBatchRead = false;
        }));

        Transaction tx = Call(TestItem.PrivateKeyA, 0, DoubleWriter, gasLimit: 1_000_000);
        Block block = BuildBlock(tx);
        block.BlockAccessList = ListOfExecution(block);
        PreWarmer.RunSpeculativePreWarm(Parent, Spec, BuildBlock(tx), () => PreWarmer.SpeculativeMarkerPublished);
        RunPreWarmCaches(PreWarmer, block);

        TransactionFootprint? footprint = PreWarmer.BalFootprints?.Find(0, tx, block.Header);
        Assert.That(footprint, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(footprint!.StorageWrites, Is.EqualTo(1));
            Assert.That(footprint.Effects.ToArray(), Has.Some.Matches<StateEffect>(effect =>
                effect.Kind == EffectKind.SetStorage && effect.Address == DoubleWriter && effect.Value == 2 && effect.ChangesReadSlot));
        }

        using IDisposable scope = ProcessingScope.Resolve<IWorldState>().BeginScope(Parent);
        IBlockAccessListManager manager = ProcessingScope.Resolve<IBlockAccessListManager>();
        manager.PrepareForProcessing(block, Spec, ProcessingOptions.None);
        manager.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
        manager.Setup(block);
        BlockReceiptsTracer tracer = new();
        tracer.StartNewBlockTrace(block);
        tracer.StartNewTxTrace(tx);
        long before = Blockchain.Metrics.BalFootprintReuses;
        using (TxProcessorLease lease = manager.RentTxProcessor(1))
        {
            Assert.That((bool)lease.Adapter.Execute(tx, tracer), Is.True);
        }
        tracer.EndTxTrace();
        Assert.That(Blockchain.Metrics.BalFootprintReuses, Is.EqualTo(before + 1));
    }

    public enum RunKind { Transfer, ContractCall, Revert }

    /// <summary>
    /// A run recorded on a predicted header, adapted to a block whose access list ordinary execution built, and taken
    /// over at its index, leaves the slice, receipt and gas that executing the transaction there leaves.
    /// </summary>
    [Test]
    public void A_recorded_run_taken_over_matches_execution_at_its_index([Values] RunKind kind)
    {
        Transaction tx = kind == RunKind.Revert
            ? Call(TestItem.PrivateKeyA, 0, Reverter, gasLimit: 1_000_000)
            : Transaction(kind == RunKind.ContractCall);
        Block block = BuildBlock(tx);
        MempoolFootprints recorded = new(Parent);
        BlockHeader predicted = block.Header.Clone();
        predicted.Beneficiary = recorded.Coinbase;
        recorded.Record(Record(tx, predicted), predicted, Spec);

        block.BlockAccessList = ListOfExecution(block);
        TransactionFootprint?[]? adapted = recorded.AdaptTo(block, Spec, LimboTraceLogger.Instance, out int count);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.EqualTo(1), "the run holds in the block");
            Assert.That(adapted?[0]?.Result.EvmExceptionType, Is.EqualTo(kind == RunKind.Revert ? EvmExceptionType.Revert : EvmExceptionType.None));
        }

        BalFootprints footprints = new(block, adapted!);

        Slice executed = ExecuteAtIndex(block, null);
        Slice reused = ExecuteAtIndex(block, footprints);

        Assert.That(reused.Executions, Is.Zero);
        AssertSameReceipts([reused.Receipt], [executed.Receipt]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reused.Result.Error, Is.EqualTo(executed.Result.Error));
            Assert.That(reused.Result.EvmExceptionType, Is.EqualTo(executed.Result.EvmExceptionType));
            Assert.That(reused.Result.ErrorDescription, Is.EqualTo(executed.Result.ErrorDescription));
            Assert.That(reused.Receipt.StatusCode, Is.EqualTo(kind == RunKind.Revert ? StatusCode.Failure : StatusCode.Success));
            Assert.That(reused.Receipt.Error, Is.EqualTo(executed.Receipt.Error));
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
        TransactionFootprint?[]? adapted = recorded.AdaptTo(block, Spec, LimboTraceLogger.Instance, out int count);
        BalFootprints? footprints = adapted is null ? null : new BalFootprints(block, adapted);

        Slice executed = ExecuteAtIndex(block, null);
        Slice reused = ExecuteAtIndex(block, footprints);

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

    private sealed record Slice(TransactionResult Result, byte[] Changes, TxReceipt Receipt, ulong SpentGas, ulong BlockGasUsed, int Executions);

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

    /// <summary>The access list of the block's single transaction, as ordinary execution generates it.</summary>
    private ReadOnlyBlockAccessList ListOfExecution(Block block)
    {
        IWorldState worldState = ProcessingScope.Resolve<IWorldState>();
        using IDisposable scope = worldState.BeginScope(Parent);
        TracedAccessWorldState traced = new(worldState, parallel: false);
        BlockAccessListAtIndex slice = new() { Index = 1 };
        traced.SetGeneratingBlockAccessList(slice);
        (ITransactionProcessor processor, _, IDisposable virtualMachine) = ProcessingScope.Resolve<BalTxProcessorFactory>().Create(traced, parallel: false);
        using (virtualMachine)
        {
            processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
            Assert.That((bool)processor.Process(block.Transactions[0], NullTxTracer.Instance, ExecutionOptions.Commit), Is.True, "execution");
        }

        return BlockAccessListDecoder.Instance.Decode(Encode(slice))!;
    }

    /// <summary>Executes the block's single transaction at its index on the block's access list, as a parallel worker does.</summary>
    private Slice ExecuteAtIndex(Block block, BalFootprints? footprints)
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
        (ITransactionProcessor inner, _, IDisposable virtualMachine) = ProcessingScope.Resolve<BalTxProcessorFactory>().Create(traced, parallel: true);
        using (virtualMachine)
        {
            using BlockAccessListValidationIndex index = BlockAccessListValidationIndex.Build(block.BlockAccessList!, block.Header, block.Transactions.Length, new());
            CountingProcessor counted = new(inner);
            ITransactionProcessor processor = footprints is null ? counted
                : new BalFootprintTransactionProcessor(counted, traced, () => footprints, LimboLogs.Instance)
                {
                    SuggestedValidationIndex = index
                };
            processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
            Transaction tx = block.Transactions[0];
            BlockReceiptsTracer tracer = new();
            tracer.StartNewBlockTrace(block);
            tracer.StartNewTxTrace(tx);
            TransactionResult result = processor.Process(tx, tracer, ExecutionOptions.Commit);
            tracer.EndTxTrace();
            return new Slice(result, Encode(slice), tracer.TxReceipts[0], tx.SpentGas, tx.BlockGasUsed, counted.Calls);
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
