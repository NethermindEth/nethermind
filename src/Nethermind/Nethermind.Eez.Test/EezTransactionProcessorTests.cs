// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezTransactionProcessorTests
{
    private static readonly byte[] StopCode = [(byte)Instruction.STOP];
    private static readonly byte[] RevertCode = [(byte)Instruction.PUSH0, (byte)Instruction.PUSH0, (byte)Instruction.REVERT];
    private static readonly byte[] InvalidCode = [(byte)Instruction.INVALID];
    private static readonly UInt256 Deposit = 3.Ether;
    private static readonly UInt256 BaseFee = 1.GWei;

    private ISpecProvider _specProvider = null!;
    private IWorldState _state = null!;
    private IDisposable _stateScope = null!;
    private EezTransactionProcessor _processor = null!;
    private Block _block = null!;

    [SetUp]
    public void Setup()
    {
        _specProvider = new TestSpecProvider(Osaka.Instance);
        _state = TestWorldStateFactory.CreateForTest();
        _stateScope = _state.BeginScope(IWorldState.PreGenesis);
        _state.CreateAccount(TestItem.AddressA, 10.Ether);
        EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        _processor = new EezTransactionProcessor(EezChainRules.Rollup0, BlobBaseFeeCalculator.Instance, _specProvider, _state, virtualMachine,
            new EthereumCodeInfoRepository(_state), LimboLogs.Instance);
        _block = Build.A.Block.WithNumber(1).WithGasLimit(30_000_000).WithBaseFeePerGas(BaseFee)
            .WithBeneficiary(TestItem.AddressC).TestObject;
        _processor.SetBlockExecutionContext(new BlockExecutionContext(_block.Header, _specProvider.GetSpec(_block.Header)));
    }

    [TearDown]
    public void TearDown() => _stateScope.Dispose();

    [TestCaseSource(nameof(SystemCalls))]
    public void Execute_SystemTransaction_MintsValueIntoEezl2OnlyIfTheCallSucceeds(byte[] eezl2Code, ulong systemBalanceWei, bool withValue, bool success,
        ulong expectedGasUsed)
    {
        DeployEezl2(eezl2Code, systemBalanceWei);
        UInt256 value = withValue ? Deposit : UInt256.Zero;
        CallOutputTracer tracer = new();
        TransactionResult result = _processor.Execute(SystemTransaction(nonce: 0, value), tracer);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.TransactionExecuted, Is.True,
            "precondition: a zero-price system transaction passes validation despite a positive base fee, and a failed call is still included");
        Assert.That(tracer.StatusCode, Is.EqualTo(success ? StatusCode.Success : StatusCode.Failure), "precondition: the EEZL2 call succeeds or fails");
        Assert.That(_state.GetBalance(EezConstants.Eezl2Address), Is.EqualTo(success ? value : UInt256.Zero),
            "the minted value is transferred to EEZL2, and a failed call moves no value");
        Assert.That(_state.GetBalance(EezConstants.SystemAddress), Is.EqualTo((UInt256)systemBalanceWei),
            "the mint only funds the call and leaves existing system ether untouched; a failed call discards the mint");
        Assert.That(_state.GetNonce(EezConstants.SystemAddress), Is.EqualTo(1UL), "the system nonce advances, even when the call fails");
        Assert.That(_state.GetBalance(TestItem.AddressC), Is.EqualTo(UInt256.Zero), "a system transaction pays no fee to the beneficiary");
        Assert.That(_block.Header.GasUsed, Is.EqualTo(expectedGasUsed), "the call is metered, and a failed call's gas still counts against the block");
    }

    private static TestCaseData[] SystemCalls() =>
    [
        new(StopCode, 0UL, true, true, GasCostOf.Transaction) { TestName = "FreshSystemAccount" },
        new(StopCode, 5UL, true, true, GasCostOf.Transaction) { TestName = "SystemAccountHoldingOutboundEther" },
        new(StopCode, 0UL, false, true, GasCostOf.Transaction) { TestName = "WithoutValueCallsEezl2WithoutMinting" },
        new(RevertCode, 5UL, true, false, GasCostOf.Transaction + 2 * GasCostOf.Base) { TestName = "RevertedCall" },
        new(InvalidCode, 5UL, true, false, EezConstants.SystemTxGasLimit) { TestName = "HaltedCall" },
    ];

    [TestCaseSource(nameof(NonProtocolFields))]
    public void Execute_SystemTransactionWithNonProtocolField_IsMalformed(Action<Transaction> mutate)
    {
        DeployEezl2(StopCode, 0);
        Transaction tx = SystemTransaction(nonce: 0, Deposit);
        mutate(tx);
        TransactionResult result = _processor.Execute(tx, new CallOutputTracer());
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction),
            "only the protocol's sender, target, budget and price may execute as a system transaction");
        Assert.That(_state.GetBalance(EezConstants.Eezl2Address), Is.EqualTo(UInt256.Zero), "a rejected transaction mints nothing");
    }

    [Test]
    public void Execute_SystemTransactionWhoseMintOverflowsTheSystemBalance_IsMalformed()
    {
        DeployEezl2(StopCode, 0);
        _state.CreateAccount(EezConstants.SystemAddress, UInt256.MaxValue);
        _state.Commit(_specProvider.GetSpec(_block.Header));
        TransactionResult result = _processor.Execute(SystemTransaction(nonce: 0, UInt256.One), new CallOutputTracer());
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction),
            "a mint that overflows the balance invalidates the transaction instead of wrapping");
        Assert.That(_state.GetBalance(EezConstants.SystemAddress), Is.EqualTo(UInt256.MaxValue), "the balance is left untouched");
    }

    [Test]
    public void Execute_SystemTransactionWithFutureNonce_IsRejected()
    {
        DeployEezl2(StopCode, 0);
        TransactionResult result = _processor.Execute(SystemTransaction(nonce: 1, Deposit), new CallOutputTracer());
        Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooHigh),
            "system transactions keep Ethereum's nonce check");
    }

    [Test]
    public void Execute_OrdinaryTransaction_StillPaysFees()
    {
        DeployEezl2(StopCode, 0);
        UInt256 tip = 1;
        TransactionResult result = _processor.Execute(OrdinaryTransaction(1, TestItem.AddressB, 21_000, 1), new CallOutputTracer());
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.TransactionExecuted, Is.True, "precondition: the ordinary transfer executes");
        Assert.That(_state.GetBalance(TestItem.AddressC), Is.EqualTo(21_000 * tip), "the beneficiary still earns the priority fee of ordinary transactions");
    }

    [TestCaseSource(nameof(FeeCollectorCalls))]
    public void Execute_OrdinaryCall_CreditsFinalBaseFeeAndKeepsPriorityFee(byte[] code, bool success, bool refund)
    {
        ConfigureFeeCollector(TestItem.AddressD, Osaka.Instance);
        DeployEezl2(code, 0);
        _state.Set(new StorageCell(EezConstants.Eezl2Address, 0), UInt256.One);
        _state.Commit(_specProvider.GetSpec(_block.Header));
        const ulong tip = 3;
        CallOutputTracer tracer = new();
        TransactionResult result = _processor.Execute(OrdinaryTransaction(tip), tracer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, "precondition: the call is included even if it reverts or halts");
            Assert.That(tracer.StatusCode == StatusCode.Success, Is.EqualTo(success), "precondition: the fixture reaches the intended EVM outcome");
            Assert.That(_block.Header.GasUsed < 26_000, Is.EqualTo(refund), "precondition: storage clear receives its real refund");
        }
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_state.GetBalance(TestItem.AddressD), Is.EqualTo(BaseFee * _block.Header.GasUsed), "base fees use final charged gas after refunds");
        Assert.That(_state.GetBalance(TestItem.AddressC), Is.EqualTo((UInt256)tip * _block.Header.GasUsed), "priority fees stay with the header beneficiary");
        Assert.That(_state.GetNonce(TestItem.AddressD), Is.EqualTo(0), "credit executes no code and increments no nonce");
    }

    [Test]
    public void Execute_SharedFeeRecipient_ReceivesBaseFeeAndTip()
    {
        ConfigureFeeCollector(TestItem.AddressC, Osaka.Instance);
        DeployEezl2(StopCode, 0);
        const ulong tip = 3;
        TransactionResult result = _processor.Execute(OrdinaryTransaction(tip), new CallOutputTracer());
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.TransactionExecuted, Is.True, "precondition: the ordinary call executes");
        Assert.That(_state.GetBalance(TestItem.AddressC), Is.EqualTo((BaseFee + tip) * _block.Header.GasUsed), "base fee credit accumulates with the tip");
    }

    [Test]
    public void Execute_NativeCall_WithCollector_PaysNoFee()
    {
        ConfigureFeeCollector(TestItem.AddressD, Osaka.Instance);
        DeployEezl2(StopCode, 0);
        TransactionResult result = _processor.Execute(SystemTransaction(0, UInt256.Zero), new CallOutputTracer());
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.TransactionExecuted, Is.True, "precondition: the native call executes despite a positive block base fee");
        Assert.That(_state.GetBalance(TestItem.AddressD), Is.EqualTo(UInt256.Zero), "native transactions credit no base fee");
    }

    [TestCase(false, false, TestName = "BeforeEip6780CollectorIsDeleted")]
    [TestCase(true, false, TestName = "Eip6780ExistingCollectorReceivesCredit")]
    [TestCase(false, true, TestName = "StatelessRulesBeforeEip6780CollectorIsDeleted")]
    [TestCase(true, true, TestName = "StatelessRulesEip6780CollectorReceivesCredit")]
    public void Execute_CollectorSelfDestruct_PreservesForkAccountLifecycle(bool eip6780, bool staticRules)
    {
        ConfigureFeeCollector(EezConstants.Eezl2Address, eip6780 ? Osaka.Instance : London.Instance, staticRules);
        DeployEezl2([(byte)Instruction.PUSH20, .. TestItem.AddressD.Bytes, (byte)Instruction.SELFDESTRUCT], 0);
        TransactionResult result = _processor.Execute(OrdinaryTransaction(3), new CallOutputTracer());
        Assert.That(result.TransactionExecuted, Is.True, "precondition: the collector contract executes SELFDESTRUCT");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_state.AccountExists(EezConstants.Eezl2Address), Is.EqualTo(eip6780), "fee credits do not undo deletion");
        Assert.That(_state.GetBalance(EezConstants.Eezl2Address),
            Is.EqualTo(eip6780 ? BaseFee * _block.Header.GasUsed : UInt256.Zero), "only a surviving account receives the credit");
    }

    [Test]
    public void Execute_OuterRevertAfterCollectorSelfDestruct_StillCreditsSurvivingCollector()
    {
        ConfigureFeeCollector(EezConstants.Eezl2Address, London.Instance);
        DeployEezl2([(byte)Instruction.PUSH20, .. TestItem.AddressD.Bytes, (byte)Instruction.SELFDESTRUCT], 0);
        byte[] outer = [0x60, 0, 0x60, 0, 0x60, 0, 0x60, 0, 0x60, 0, 0x73, .. EezConstants.Eezl2Address.Bytes,
            0x62, 0x01, 0x11, 0x70, 0xf1, 0x60, 0, 0x60, 0, 0xfd];
        _state.CreateAccount(TestItem.AddressB, 0);
        _state.InsertCode(TestItem.AddressB, outer, _specProvider.GetSpec(_block.Header));
        _state.Commit(_specProvider.GetSpec(_block.Header));
        CallOutputTracer tracer = new();
        TransactionResult result = _processor.Execute(OrdinaryTransaction(3, TestItem.AddressB), tracer);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, "precondition: the reverted call is included");
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Failure), "precondition: outer frame reverts the nested SELFDESTRUCT");
        }
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(_state.AccountExists(EezConstants.Eezl2Address), Is.True, "rollback restores the collector account");
        Assert.That(_state.GetBalance(EezConstants.Eezl2Address), Is.EqualTo(BaseFee * _block.Header.GasUsed), "reverted calls still credit base fees");
    }

    private void ConfigureFeeCollector(Address collector, IReleaseSpec fork, bool staticRules = false)
    {
        using JsonDocument genesis = JsonDocument.Parse($"{{\"config\":{{\"feeCollector\":\"{collector}\"}}}}");
        EezChainRules rules = EezChainRules.FromGenesis(genesis.RootElement);
        _specProvider = new EezSpecProvider(new TestSpecProvider(fork), rules);
        EthereumVirtualMachine vm = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        _processor = new EezTransactionProcessor(staticRules ? EezChainRules.Rollup0 : rules, BlobBaseFeeCalculator.Instance, _specProvider, _state, vm,
            new EthereumCodeInfoRepository(_state), LimboLogs.Instance);
        _processor.SetBlockExecutionContext(new BlockExecutionContext(_block.Header, _specProvider.GetSpec(_block.Header)));
    }

    private Transaction OrdinaryTransaction(ulong tip, Address? to = null, ulong gasLimit = 100_000, ulong value = 0) =>
        Build.A.Transaction.WithTo(to ?? EezConstants.Eezl2Address).WithValue(value).WithGasPrice(BaseFee + tip).WithGasLimit(gasLimit)
        .SignedAndResolved(new EthereumEcdsa(_specProvider.ChainId), TestItem.PrivateKeyA).TestObject;

    private static TestCaseData[] FeeCollectorCalls() =>
    [
        new(new byte[] { (byte)Instruction.PUSH0, (byte)Instruction.PUSH0, (byte)Instruction.SSTORE, (byte)Instruction.STOP }, true, true)
            { TestName = "StorageClearCreditsAfterRefund" },
        new(new byte[] { (byte)Instruction.PUSH0, (byte)Instruction.PUSH0, (byte)Instruction.SSTORE,
            (byte)Instruction.PUSH0, (byte)Instruction.PUSH0, (byte)Instruction.REVERT }, false, false) { TestName = "RevertedCallStillPays" },
        new(InvalidCode, false, false) { TestName = "HaltedCallStillPays" },
    ];

    private static TestCaseData[] NonProtocolFields() =>
    [
        Mutation(static tx => tx.SenderAddress = TestItem.AddressA, "OtherSender"),
        Mutation(static tx => tx.To = TestItem.AddressB, "OtherTarget"),
        Mutation(static tx => tx.GasLimit = GasCostOf.Transaction, "OtherGasLimit"),
        Mutation(static tx => tx.GasPrice = BaseFee, "NonZeroGasPrice"),
        Mutation(static tx => tx.DecodedMaxFeePerGas = BaseFee, "NonZeroMaxFee"),
        Mutation(static tx => tx.AccessList = AccessList.Empty, "AccessList"),
        Mutation(static tx => tx.AuthorizationList = [], "AuthorizationList"),
        Mutation(static tx => tx.BlobVersionedHashes = [], "BlobVersionedHashes"),
    ];

    private static TestCaseData Mutation(Action<Transaction> mutate, string name) => new(mutate) { TestName = name };

    private void DeployEezl2(byte[] code, ulong systemBalanceWei)
    {
        IReleaseSpec spec = _specProvider.GetSpec(_block.Header);
        _state.CreateAccount(EezConstants.Eezl2Address, 0);
        _state.InsertCode(EezConstants.Eezl2Address, code, spec);
        if (systemBalanceWei > 0) _state.CreateAccount(EezConstants.SystemAddress, systemBalanceWei);
        _state.Commit(spec);
        _state.CommitTree(0);
    }

    private Transaction SystemTransaction(ulong nonce, UInt256 value)
    {
        Transaction tx = SystemTransactions.Create(_specProvider.ChainId, nonce, value);
        tx.Hash = tx.CalculateHash();
        return tx;
    }
}
