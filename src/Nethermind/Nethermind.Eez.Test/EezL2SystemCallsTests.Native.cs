// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Text.Json;
using Autofac;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezL2SystemCallsTests
{
    private static readonly byte[] StopCode = [(byte)Instruction.STOP];
    private static readonly byte[] RevertCode = [(byte)Instruction.PUSH0, (byte)Instruction.PUSH0, (byte)Instruction.REVERT];

    [TestCase("success", 21_160UL, TestName = "Execute_NativeSuccess_MetersGasWithoutFeesOrNonce")]
    [TestCase("revert", 21_160UL, TestName = "Execute_NativeRevert_RollsBackMintAndMetersGas")]
    [TestCase("halt", 16_777_216UL, TestName = "Execute_NativeHalt_RollsBackMintAndChargesFullBudget")]
    public void Execute_NativeEnvelope_MetersGasAndPreservesNonceAndFees(string outcome, ulong expectedGas) =>
        WithProcessor(NativeRules(), (state, processor, header) =>
        {
            state.CreateAccount(TestItem.AddressC, 13);
            state.CreateAccount(TestItem.AddressD, 11);
            SeedManager(state, outcome switch { "revert" => RevertCode, "halt" => [(byte)Instruction.INVALID], _ => StopCode }, 5, 17);
            CallOutputTracer tracer = new();
            TransactionResult result = processor.Execute(NativeTransaction(7, EezChainRules.RollupXSystemTxGasCap, Selector(EezCalldata.LoadExecutionTableSelector)), tracer);
            using (Assert.EnterMultipleScope())
            {
                Assert.That((result.TransactionExecuted, tracer.StatusCode, state.GetNonce(Address.SystemUser), header.GasUsed),
                    Is.EqualTo((true, (byte)(outcome == "success" ? 1 : 0), 8UL, expectedGas)));
                Assert.That((state.GetBalance(Address.SystemUser), state.GetBalance(EezConstants.RollupXEezl2Address), state.GetBalance(TestItem.AddressC), state.GetBalance(TestItem.AddressD)),
                    Is.EqualTo(((UInt256)17, (UInt256)(outcome == "success" ? 12 : 5), (UInt256)13, (UInt256)11)));
            }
        });

    [TestCase(100_001UL, false, TestName = "Execute_NativeWrongPositionGas_RejectsWithoutChangingReceivedBudget(True)")]
    [TestCase(99_999UL, false, TestName = "Execute_NativeWrongPositionGas_RejectsWithoutChangingReceivedBudget(False)")]
    [TestCase(100_000UL, true, TestName = "Execute_NativeExactRemainingGas_Accepts(True)")]
    [TestCase(0UL, true, TestName = "Execute_NativeExactRemainingGas_Accepts(False)")]
    public void Execute_NativePositionGas_AcceptsOnlyTheExactRemainingBudget(ulong budget, bool accepted) =>
        WithProcessor(NativeRules(), (state, processor, header) =>
        {
            ulong used = budget == 0 ? 0 : header.GasLimit - 100_000;
            header.GasUsed = used;
            Transaction tx = NativeTransaction(0, budget == 0 ? EezChainRules.RollupXSystemTxGasCap : budget);
            ulong gas = tx.GasLimit;
            if (accepted)
            {
                state.CreateAccount(tx.To!, 0, 1);
                state.InsertCode(tx.To!, StopCode, Osaka.Instance);
                state.Commit(Osaka.Instance);
            }
            TransactionResult result = processor.Execute(tx, new CallOutputTracer());
            using (Assert.EnterMultipleScope())
            {
                Assert.That((result.TransactionExecuted, header.GasUsed, state.GetNonce(Address.SystemUser)),
                    Is.EqualTo((accepted, used + (accepted ? 21_160UL : 0UL), 0UL)));
                if (!accepted) Assert.That(tx.GasLimit, Is.EqualTo(gas));
            }
        });

    [Test]
    public void Execute_NativePositionBudgetBelowGasRequirement_Rejects([Values] bool belowIntrinsic) =>
        WithProcessor(NativeRules(), (state, processor, header) =>
        {
            ulong budget = belowIntrinsic ? 1000UL : 200_000UL;
            header.GasUsed = header.GasLimit - budget;
            byte[] data = new byte[10_000];
            data.AsSpan().Fill(1);
            BinaryPrimitives.WriteUInt32BigEndian(data, EezCalldata.ExecuteIncomingCrossChainCallSelector);
            TransactionResult result = processor.Execute(NativeTransaction(0, budget, data: data), new CallOutputTracer());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Error, Is.EqualTo(belowIntrinsic ? TransactionResult.ErrorType.GasLimitBelowIntrinsicGas : TransactionResult.ErrorType.GasLimitBelowFloorGas),
                    "the position-correct budget must still cover intrinsic gas and the calldata floor");
                Assert.That((header.GasUsed, state.AccountExists(Address.SystemUser)), Is.EqualTo((header.GasLimit - budget, false)));
            }
        });

    [Test]
    public void Execute_NativeOnLegacyProfile_RejectsBeforeSystemCallDispatch([Values] bool rollupX) =>
        WithProcessor(rollupX ? EezChainRules.RollupX(NativeSchedule()) : EezChainRules.Rollup0, (_, processor, header) =>
            Assert.That((processor.Execute(NativeTransaction(0, EezChainRules.RollupXSystemTxGasCap), new CallOutputTracer()).TransactionExecuted, header.GasUsed),
                Is.EqualTo((false, 0UL))));

    [Test]
    public void Execute_NativeNonProtocolFields_RejectBeforeChangingState([Values("chain", "source", "sender", "nonce", "fees", "signature", "target", "type", "blobfee")] string field) =>
        WithProcessor(NativeRules(), (state, processor, header) =>
        {
            Transaction tx = NativeTransaction(0, EezChainRules.RollupXSystemTxGasCap);
            switch (field)
            {
                case "chain": tx.ChainId = 2; break;
                case "source": tx.ExtensionData = null; break;
                case "sender": tx.SenderAddress = EezConstants.SystemAddress; break;
                case "nonce": tx.Nonce = 1; break;
                case "fees": tx.GasPrice = 1; break;
                case "signature": tx.Signature = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject.Signature; break;
                case "target": tx.To = TestItem.AddressA; break;
                case "type": tx.Type = EezConstants.SystemTxType; break;
                case "blobfee": tx.MaxFeePerBlobGas = UInt256.Zero; break;
            }
            using (Assert.EnterMultipleScope())
            {
                if (field is "target" or "type")
                    Assert.That(() => processor.Execute(tx, new CallOutputTracer()), Throws.TypeOf<EezSettlementException>());
                else
                    Assert.That(processor.Execute(tx, new CallOutputTracer()).TransactionExecuted, Is.False);
                Assert.That((state.GetNonce(Address.SystemUser), header.GasUsed), Is.EqualTo((0UL, 0UL)));
            }
        });

    [Test]
    public void Execute_NativeMintOverflow_RejectsWithoutGasOrBalanceChanges() =>
        WithProcessor(NativeRules(), (state, processor, header) =>
        {
            SeedManager(state, StopCode, 5, 1);
            TransactionResult result = processor.Execute(NativeTransaction(UInt256.MaxValue, EezChainRules.RollupXSystemTxGasCap), new CallOutputTracer());
            Assert.That((result.TransactionExecuted, state.GetNonce(Address.SystemUser), state.GetBalance(Address.SystemUser),
                    state.GetBalance(EezConstants.RollupXEezl2Address), header.GasUsed),
                Is.EqualTo((false, 8UL, UInt256.One, (UInt256)5, 0UL)));
        });

    [Test]
    public void Execute_EthereumSystemCallRetainsItsFeeFreeNonceFreePath([Values] bool native) =>
        WithProcessor(native ? NativeRules() : EezChainRules.Rollup0, (state, processor, header) =>
        {
            state.CreateAccount(Address.SystemUser, 17, 8);
            state.CreateAccount(TestItem.AddressB, 0, 1);
            state.InsertCode(TestItem.AddressB, Counter, Osaka.Instance);
            state.Set(new StorageCell(TestItem.AddressB, UInt256.Zero), 10);
            state.Commit(Osaka.Instance);
            TransactionResult result = processor.Execute(new Transaction { SenderAddress = Address.SystemUser, To = TestItem.AddressB, GasLimit = 100_000 }, new CallOutputTracer());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransactionExecuted, Is.True, result.ToString());
                Assert.That((state.GetNonce(Address.SystemUser), state.GetBalance(Address.SystemUser), header.GasUsed, ReadStorage(state, TestItem.AddressB)),
                    Is.EqualTo((8UL, (UInt256)17, 0UL, (UInt256)11)));
            }
        });

    [Test]
    public void Execute_NativeProfile_OrdinaryTransactionsRetainNonceValueAndFees([Values] bool revert) =>
        WithProcessor(NativeRules(), (state, processor, _) =>
        {
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1.Ether, 5);
            state.CreateAccount(TestItem.AddressB, 5, 1);
            state.CreateAccount(TestItem.AddressC, 13);
            state.CreateAccount(TestItem.AddressD, 11);
            state.InsertCode(TestItem.AddressB, revert ? RevertCode : StopCode, Osaka.Instance);
            state.Commit(Osaka.Instance);
            TransactionResult result = processor.Execute(UserTx(5, TestItem.AddressB, 7), new CallOutputTracer());
            ulong gas = revert ? 21_004UL : 21_000UL;
            Assert.That((result.TransactionExecuted, state.GetNonce(TestItem.PrivateKeyA.Address), state.GetBalance(TestItem.PrivateKeyA.Address),
                    state.GetBalance(TestItem.AddressB), state.GetBalance(TestItem.AddressC), state.GetBalance(TestItem.AddressD)),
                Is.EqualTo((true, 6UL, 1.Ether - gas * 2.GWei - (revert ? UInt256.Zero : (UInt256)7), (UInt256)(revert ? 5 : 12),
                    (UInt256)13 + gas * 1.GWei, (UInt256)11 + gas * 1.GWei)));
        });

    [Test]
    public void CallAndRestore_NativeEnvelope_DoesNotDecrementSystemNonce() =>
        WithProcessor(NativeRules(), (state, processor, _) =>
        {
            SeedManager(state, StopCode, 5, 17);
            TransactionResult result = processor.CallAndRestore(NativeTransaction(7, EezChainRules.RollupXSystemTxGasCap), new CallOutputTracer());
            Assert.That((result.TransactionExecuted, state.GetNonce(Address.SystemUser), state.GetBalance(Address.SystemUser), state.GetBalance(EezConstants.RollupXEezl2Address)),
                Is.EqualTo((true, 8UL, (UInt256)17, (UInt256)5)));
        });

    [Test]
    public void Rules_NativeCopy_PreservesWireProfileAndCleanupAddresses()
    {
        EezChainRules rules = NativeRules().WithoutConsensusLayerCalls();
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((rules.SystemTransactionType, rules.BurnedAtBlockStart.Length, rules.FeeCollector), Is.EqualTo((EezConstants.NativeSystemTxType, 0, TestItem.AddressD)));
        Assert.That(rules.ProtocolBalanceAccounts, Is.EquivalentTo(new[] { Address.SystemUser, EezConstants.RollupXEezl2Address }));
    }

    [Test]
    public void Rules_NativeReservedCollector_Rejects([Values("zero", "system", "manager")] string address) =>
        Assert.That(() => EezChainRules.NativeRollupX(NativeSchedule(), address switch
        {
            "system" => Address.SystemUser,
            "manager" => EezConstants.RollupXEezl2Address,
            _ => Address.Zero,
        }), Throws.TypeOf<ArgumentException>());

    private static RollupXSchedule NativeSchedule() => new(2, 6, new RollupXL1Reference(1, 10, TestItem.KeccakA, 100, TestItem.KeccakB), 100);
    private static EezChainRules NativeRules() => EezChainRules.NativeRollupX(NativeSchedule(), TestItem.AddressD);

    private static void SeedManager(IWorldState state, byte[] code, UInt256 managerBalance, UInt256? systemBalance = null)
    {
        if (systemBalance is not null) state.CreateAccount(Address.SystemUser, systemBalance.Value, 8);
        state.CreateAccount(EezConstants.RollupXEezl2Address, managerBalance, 1);
        state.InsertCode(EezConstants.RollupXEezl2Address, code, Osaka.Instance);
        state.Commit(Osaka.Instance);
    }

    private static Transaction UserTx(ulong nonce, Address to, UInt256 value, ulong gas = 100_000) => Build.A.Transaction.WithChainId(1)
        .WithNonce(nonce).WithTo(to).WithValue(value).WithGasLimit(gas).WithGasPrice(2.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;

    private static void WithProcessor(EezChainRules rules, Action<IWorldState, ITransactionProcessor, BlockHeader> action)
        => WithProcessor(rules, (_, state, processor, header) => action(state, processor, header));

    private static void WithProcessor(EezChainRules rules, Action<ILifetimeScope, IWorldState, ITransactionProcessor, BlockHeader> action)
    {
        using IContainer container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(Osaka.Instance))
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Osaka.Instance) { ChainId = 1 })
            .AddModule(EezTestProfiles.CreateModule(new EezConfig(), rules))
            .Build();
        IWorldStateScopeProvider scopeProvider = container.Resolve<IWorldStateManager>().CreateResettableWorldState();
        using ILifetimeScope scope = container.BeginLifetimeScope(builder => builder
            .AddSingleton<IWorldStateScopeProvider>(scopeProvider)
            .AddModule(container.Resolve<IBlockValidationModule[]>()));
        IWorldState state = scope.Resolve<IWorldState>();
        using IDisposable stateScope = state.BeginScope(IWorldState.PreGenesis);
        ITransactionProcessor processor = scope.Resolve<ITransactionProcessor>();
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(30_000_000).WithBeneficiary(TestItem.AddressC).TestObject;
        header.IsPostMerge = true;
        header.BaseFeePerGas = 1.GWei;
        processor.SetBlockExecutionContext(new BlockExecutionContext(header, scope.Resolve<ISpecProvider>().GetSpec(header)));
        action(scope, state, processor, header);
    }

    private static byte[] Selector(uint selector)
    {
        byte[] input = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(input, selector);
        return input;
    }

    private static Transaction NativeTransaction(UInt256 value, ulong gas, ReadOnlyMemory<byte> data = default)
    {
        Transaction tx = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = 1,
            ExtensionData = TestItem.KeccakC,
            SenderAddress = Address.SystemUser,
            To = EezConstants.RollupXEezl2Address,
            Value = value,
            GasLimit = gas,
            Data = data.IsEmpty ? Selector(EezCalldata.ExecuteIncomingCrossChainCallSelector) : data,
        };
        EezNativeSystemTxDecoder decoder = new(EezConstants.RollupXEezl2Address);
        byte[] encoded = new byte[decoder.GetLength(tx, RlpBehaviors.SkipTypedWrapping)];
        RlpWriter writer = RlpWriter.ContentWriter(encoded);
        decoder.Encode(tx, ref writer, RlpBehaviors.SkipTypedWrapping);
        tx.Hash = Keccak.Compute(encoded);
        return tx;
    }

    [TestCase(false, 0UL, false)]
    [TestCase(true, 30_000UL, false)]
    [TestCase(false, 30_000UL, true)]
    [TestCase(false, 21_000UL, true)]
    [TestCase(true, 42_000UL, true)]
    public void Execute_NativeCollectorCapacity_UsesExactFinalCredit(bool beneficiary, ulong headroom, bool accepted)
    {
        Address collector = beneficiary ? TestItem.AddressC : TestItem.AddressD;
        EezChainRules rules = EezChainRules.NativeRollupX(NativeSchedule(), collector);
        WithProcessor(rules, (state, processor, _) =>
        {
            UInt256 balance = UInt256.MaxValue - headroom * 1.GWei;
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1.Ether, 5);
            state.CreateAccount(TestItem.AddressB, 5, 1);
            state.CreateAccount(collector, balance);
            if (!beneficiary) state.CreateAccount(TestItem.AddressC, 13);
            state.InsertCode(TestItem.AddressB, StopCode, Osaka.Instance);
            state.Commit(Osaka.Instance);
            Transaction tx = UserTx(5, TestItem.AddressB, 0);
            TransactionResult result = default;
            if (accepted) result = processor.Execute(tx, new CallOutputTracer());
            else Assert.That(() => processor.Execute(tx, new CallOutputTracer()), Throws.TypeOf<InvalidBlockException>());
            UInt256 credit = 21_000UL * 1.GWei;
            using (Assert.EnterMultipleScope())
            {
                if (accepted) Assert.That(result.TransactionExecuted, Is.True, result.ToString());
                Assert.That(state.GetBalance(collector), Is.EqualTo(accepted ? balance + credit + (beneficiary ? credit : UInt256.Zero) : balance));
                if (!beneficiary) Assert.That(state.GetBalance(TestItem.AddressC), Is.EqualTo((UInt256)13 + (accepted ? credit : UInt256.Zero)));
            }
        });
    }

    [Test]
    public void Execute_NativeFreeTransaction_IgnoresUnusedCollectorCapacity() =>
        WithProcessor(NativeRules(), (state, processor, _) =>
        {
            state.CreateAccount(TestItem.AddressD, UInt256.MaxValue);
            SeedManager(state, StopCode, 0);
            TransactionResult result = processor.Execute(NativeTransaction(0, EezChainRules.RollupXSystemTxGasCap), new CallOutputTracer());
            Assert.That((result.TransactionExecuted, state.GetBalance(TestItem.AddressD)), Is.EqualTo((true, UInt256.MaxValue)), result.ToString());
        });

    [Test]
    public void Execute_CollectorCreatedAndDestroyed_UsesProfileFeeRule([Values] bool native)
    {
        Address collector = ContractAddress.From(TestItem.PrivateKeyA.Address, 5);
        using JsonDocument genesis = JsonSerializer.SerializeToDocument(new { config = new { feeCollector = collector.ToString() } });
        EezChainRules rules = native ? EezChainRules.NativeRollupX(NativeSchedule(), collector) : EezChainRules.FromGenesis(genesis.RootElement);
        WithProcessor(rules, (state, processor, header) =>
        {
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1.Ether, 5);
            state.CreateAccount(TestItem.AddressC, 13);
            state.CreateAccount(collector, 17);
            state.Commit(Osaka.Instance);
            byte[] initCode = [(byte)Instruction.PUSH1, 1, (byte)Instruction.PUSH0, (byte)Instruction.SSTORE,
                (byte)Instruction.PUSH20, .. TestItem.AddressC.Bytes, (byte)Instruction.SELFDESTRUCT];
            Transaction tx = Build.A.Transaction.WithChainId(1).WithNonce(5).WithCode(initCode).WithValue(0)
                .WithGasLimit(1_000_000).WithGasPrice(2.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            CallOutputTracer tracer = new();
            TransactionResult result = processor.Execute(tx, tracer);
            state.Get(new StorageCell(collector, UInt256.Zero), out UInt256 stored);
            ulong gas = header.GasUsed;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(gas, Is.GreaterThan(21_000UL));
                Assert.That((result.TransactionExecuted, tracer.StatusCode, state.GetBalance(TestItem.PrivateKeyA.Address), state.GetNonce(TestItem.PrivateKeyA.Address),
                        state.GetBalance(TestItem.AddressC)),
                    Is.EqualTo((true, StatusCode.Success, 1.Ether - gas * 2.GWei, 6UL, (UInt256)30 + gas * 1.GWei)));
                Assert.That((state.AccountExists(collector), state.GetBalance(collector), state.GetNonce(collector), state.GetCode(collector).Length, stored),
                    Is.EqualTo((native, native ? gas * 1.GWei : UInt256.Zero, 0UL, 0, UInt256.Zero)));
            }
        });
    }

    [Test]
    public void Execute_NativeGroup_ClearsResidueAfterSuccessfulOrRevertedUser([Values] bool revert, [Values] bool existingSystem) =>
        WithProcessor(GroupRules(), (state, processor, _) =>
        {
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1.Ether);
            state.CreateAccount(TestItem.AddressB, 0, 1);
            state.InsertCode(TestItem.AddressB, revert ? RevertCode : StopCode, Osaka.Instance);
            SeedManager(state, StopCode, 5, existingSystem ? (UInt256)17 : null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(processor.Execute(GroupTransaction(EezCalldata.LoadExecutionTableSelector, 7), new CallOutputTracer()).TransactionExecuted, Is.True);
                Assert.That(state.GetBalance(EezConstants.RollupXEezl2Address), Is.EqualTo((UInt256)12), "load residue survives until the paired user completes");
            }
            CallOutputTracer tracer = new();
            Assert.That(processor.Execute(UserTx(0, TestItem.AddressB, 1), tracer).TransactionExecuted, Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That((tracer.StatusCode, state.GetBalance(Address.SystemUser), state.GetBalance(EezConstants.RollupXEezl2Address),
                        state.GetNonce(Address.SystemUser), state.GetNonce(TestItem.PrivateKeyA.Address)),
                    Is.EqualTo((revert ? StatusCode.Failure : StatusCode.Success, UInt256.Zero, UInt256.Zero, existingSystem ? 8UL : 0UL, 1UL)));
                Assert.That(state.GetBalance(TestItem.AddressD), Is.GreaterThan(UInt256.Zero), "ordinary base fees still reach the collector");
            }
        });

    [Test]
    public void Execute_NativeInbound_CleansWithinItsOwnTransaction([Values] bool revert, [Values] bool existingSystem) =>
        WithProcessor(GroupRules(), (state, processor, _) =>
        {
            SeedManager(state, revert ? RevertCode : StopCode, 5, existingSystem ? (UInt256)17 : null);
            CallOutputTracer tracer = new();
            Assert.That((processor.Execute(GroupTransaction(EezCalldata.ExecuteIncomingCrossChainCallSelector, 7), tracer).TransactionExecuted, tracer.StatusCode,
                    state.GetBalance(Address.SystemUser), state.GetBalance(EezConstants.RollupXEezl2Address), state.GetNonce(Address.SystemUser)),
                Is.EqualTo((true, revert ? StatusCode.Failure : StatusCode.Success, UInt256.Zero, UInt256.Zero, existingSystem ? 8UL : 0UL)));
        });

    [Test]
    public void CallAndRestore_NativeLoad_DoesNotPublishAGroupCursor() =>
        WithProcessor(GroupRules(), (state, processor, _) =>
        {
            SeedManager(state, StopCode, 5);
            Transaction load = GroupTransaction(EezCalldata.LoadExecutionTableSelector, 7);
            Assert.That(processor.CallAndRestore(load, new CallOutputTracer()).TransactionExecuted, Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(state.AccountExists(Address.SystemUser), Is.False, "preview mint creation must roll back with the call");
                Assert.That(state.GetBalance(EezConstants.RollupXEezl2Address), Is.EqualTo((UInt256)5));
            }
            Assert.That(processor.Execute(load, new CallOutputTracer()).TransactionExecuted, Is.True,
                "discarding a preview must not make the actual load look like an interrupted group");
        });

    [Test]
    public void Execute_NativeRejectedLoad_DoesNotPublishAGroupCursor() =>
        WithProcessor(GroupRules(), (state, processor, _) =>
        {
            SeedManager(state, StopCode, 5);
            Transaction rejected = GroupTransaction(EezCalldata.LoadExecutionTableSelector, 0);
            rejected.GasLimit = 100;
            Assert.That((processor.Execute(rejected, new CallOutputTracer()).TransactionExecuted,
                    processor.Execute(GroupTransaction(EezCalldata.LoadExecutionTableSelector, 0), new CallOutputTracer()).TransactionExecuted),
                Is.EqualTo((false, true)));
        });

    [Test]
    public void Execute_NativeRejectedUser_RetainsPendingGroupUntilAcceptedUser() =>
        WithProcessor(GroupRules(), (state, processor, _) =>
        {
            state.CreateAccount(TestItem.PrivateKeyA.Address, 1.Ether);
            SeedManager(state, StopCode, 5);
            Assert.That((processor.Execute(GroupTransaction(EezCalldata.LoadExecutionTableSelector, 7), new CallOutputTracer()).TransactionExecuted,
                    processor.Execute(UserTx(1, TestItem.AddressB, 1), new CallOutputTracer()).TransactionExecuted, state.GetBalance(EezConstants.RollupXEezl2Address)),
                Is.EqualTo((true, false, (UInt256)12)));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(processor.Execute(UserTx(0, TestItem.AddressB, 1), new CallOutputTracer()).TransactionExecuted, Is.True);
                Assert.That(state.GetBalance(EezConstants.RollupXEezl2Address), Is.EqualTo(UInt256.Zero),
                    "a rejected user must not consume the load's pending cleanup");
            }
        });

    private static EezChainRules GroupRules() => EezChainRules.NativeRollupX(NativeSchedule(), TestItem.AddressD, 2);

    private static Transaction GroupTransaction(uint selector, UInt256 value) =>
        NativeTransaction(value, EezChainRules.RollupXSystemTxGasCap, data: Selector(selector));
}
