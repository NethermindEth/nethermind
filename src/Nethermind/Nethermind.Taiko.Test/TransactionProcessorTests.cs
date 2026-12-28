// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.Evm.State;
using NUnit.Framework;
using System.Collections;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core.Test;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Taiko.TaikoSpec;
using Nethermind.Evm.TransactionProcessing;

namespace Nethermind.Taiko.Test;

public class TransactionProcessorTests
{
    private TaikoOntakeReleaseSpec _spec;
    private ISpecProvider _specProvider;
    private IEthereumEcdsa _ethereumEcdsa;
    private TaikoTransactionProcessor? _transactionProcessor;
    private IWorldState? _stateProvider;
    private IDisposable _worldStateCloser;
    private readonly Address SelfDestructAddress = new("0x89aa9b2ce05aaef815f25b237238c0b4ffff6ae3");

    private static readonly UInt256 AccountBalance = 1.Ether;

    [SetUp]
    public void Setup()
    {
        _spec = new TaikoOntakeReleaseSpec();
        _spec.FeeCollector = TestItem.AddressB;
        _specProvider = new TestSpecProvider(_spec);
        _ethereumEcdsa = new EthereumEcdsa(_specProvider.ChainId);

        _stateProvider = TestWorldStateFactory.CreateForTest();
        _worldStateCloser = _stateProvider.BeginScope(IWorldState.PreGenesis);
        _stateProvider.CreateAccount(TestItem.AddressA, AccountBalance);
        _stateProvider.Commit(_specProvider.GenesisSpec);
        _stateProvider.CommitTree(0);

        EthereumCodeInfoRepository codeInfoRepository = new(_stateProvider);
        VirtualMachine<EthereumGasPolicy> virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        _transactionProcessor = new TaikoTransactionProcessor(BlobBaseFeeCalculator.Instance, _specProvider, _stateProvider, virtualMachine, codeInfoRepository, LimboLogs.Instance);
    }

    [TearDown]
    public void TearDown() =>
        _worldStateCloser.Dispose();

    [Test]
    public void BuildUp_skips_empty_fee_recipients([Values(0, 100)] byte beneficiaryShare)
    {
        Transaction tx = Build.A.Transaction
            .WithGasPrice(1)
            .WithGasLimit(21000)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

        byte[] extraData = new byte[32];
        extraData[31] = beneficiaryShare;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx)
            .WithBaseFeePerGas(1)
            .WithExtraData(extraData)
            .WithBeneficiary(TestItem.AddressC).WithGasLimit(100000).TestObject;

        _transactionProcessor!.BuildUp(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider!.AccountExists(_spec.FeeCollector!), Is.EqualTo(beneficiaryShare == 0));
            Assert.That(_stateProvider.AccountExists(TestItem.AddressC), Is.EqualTo(beneficiaryShare == 100));
        }
    }

    [TestCaseSource(nameof(FeesDistributionTests))]
    public void Fees_distributed_correctly(byte basefeeSharingPct, UInt256 goesToTreasury, UInt256 goesToBeneficiary, ulong gasPrice)
    {
        ulong gasLimit = 100000;
        Address beneficiaryAddress = TestItem.AddressC;

        Transaction tx = Build.A.Transaction
            .WithValue(1)
            .WithGasPrice(gasPrice)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

        byte[] extraData = new byte[32];
        extraData[31] = basefeeSharingPct;

        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx)
            .WithBaseFeePerGas(gasPrice)
            .WithExtraData(extraData)
            .WithBeneficiary(beneficiaryAddress).WithGasLimit(gasLimit).TestObject;

        _transactionProcessor!.SetBlockExecutionContext(new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)));
        _transactionProcessor!.Execute(tx, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider!.GetBalance(_spec.FeeCollector!), Is.EqualTo(goesToTreasury));
            Assert.That(_stateProvider.GetBalance(beneficiaryAddress), Is.EqualTo(goesToBeneficiary));
        }
    }

    [Test]
    public void Contract_sender_executes_and_pays_fees_when_sender_code_check_skipped()
    {
        // Relaxing EIP-3607 without wrapping the spec keeps the concrete ITaikoReleaseSpec that PayFees casts to.
        _spec.IsEip3607Enabled = true;
        _stateProvider!.InsertCode(TestItem.AddressA, Bytes.FromHexString("0x600060"), _spec);
        _stateProvider!.Commit(_spec);

        ulong gasLimit = 100000;
        Transaction tx = Build.A.Transaction
            .WithValue(1)
            .WithGasPrice(1)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx)
            .WithBaseFeePerGas(1)
            .WithExtraData(new byte[32])
            .WithBeneficiary(TestItem.AddressC).WithGasLimit(gasLimit).TestObject;

        _transactionProcessor!.SkipSenderChecks = true;
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)));

        TransactionResult result = _transactionProcessor.Process(tx, NullTxTracer.Instance, ExecutionOptions.Commit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider!.GetBalance(_spec.FeeCollector!), Is.GreaterThan(UInt256.Zero));
        }
    }

    public static IEnumerable FeesDistributionTests
    {
        get
        {
            static object[] Typed(int basefeeSharingPct, ulong goesToTreasury, ulong goesToBeneficiary, ulong gasPrice)
                => [(byte)basefeeSharingPct, (UInt256)goesToTreasury, (UInt256)goesToBeneficiary, gasPrice];

            yield return new TestCaseData(Typed(0, 21000, 0, 1)) { TestName = "All goes to treasury" };
            yield return new TestCaseData(Typed(100, 0, 21000, 1)) { TestName = "All goes to beneficiary" };

            yield return new TestCaseData(Typed(50, 10500, 10500, 1)) { TestName = "50/50" };

            yield return new TestCaseData(Typed(75, 5250, 15750, 1)) { TestName = "1/4 to treasury" };
            yield return new TestCaseData(Typed(99, 210, 20790, 1)) { TestName = "Smallest value to treasury" };
            yield return new TestCaseData(Typed(1, 20790, 210, 1)) { TestName = "Smallest value to beneficiary" };

            yield return new TestCaseData(Typed(128, 0, 21000, 1)) { TestName = "Out of borders" };

            yield return new TestCaseData(Typed(11, 18690, 2310, 1)) { TestName = "Prime value #1" };
            yield return new TestCaseData(Typed(7, 19530, 1470, 1)) { TestName = "Prime value #2" };
            yield return new TestCaseData(Typed(97, 630, 20370, 1)) { TestName = "Prime value #3" };

            yield return new TestCaseData(Typed(97, 1890, 61110, 3)) { TestName = "Prime value and price gas #1" };
            yield return new TestCaseData(Typed(97, 69930, 2261070, 111)) { TestName = "Prime value and price gas #2" };
            yield return new TestCaseData(Typed(97, 3843630, 124277370, 6101)) { TestName = "Prime value and price gas #3" };
        }
    }

    [Test]
    public void Transaction_tip_and_base_fee_handling([Values] bool isAnchorTx)
    {
        ulong gasLimit = 21000;
        UInt256 gasPrice = 20;
        UInt256 baseFee = 5;
        UInt256 tipFee = gasPrice - baseFee;
        Address beneficiaryAddress = TestItem.AddressC;

        _stateProvider!.CreateAccount(beneficiaryAddress, AccountBalance);

        Transaction tx = Build.A.Transaction
            .WithGasPrice(gasPrice)
            .WithMaxFeePerGas(gasPrice)
            .WithMaxPriorityFeePerGas(tipFee)
            .WithGasLimit(gasLimit)
            .WithType(TxType.EIP1559)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA)
            .TestObject;

        tx.IsAnchorTx = isAnchorTx;

        Block block = Build.A.Block.WithNumber(1)
            .WithTransactions(tx)
            .WithBaseFeePerGas(baseFee)
            .WithBeneficiary(beneficiaryAddress)
            .WithGasLimit(gasLimit)
            .TestObject;

        UInt256 initialCoinbaseBalance = _stateProvider.GetBalance(beneficiaryAddress);
        UInt256 initialTreasuryBalance = _stateProvider.GetBalance(_spec.FeeCollector!);

        FeesTracer tracer = new();
        _transactionProcessor!.SetBlockExecutionContext(new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)));
        _transactionProcessor!.Execute(tx, tracer);

        UInt256 finalCoinbaseBalance = _stateProvider.GetBalance(beneficiaryAddress);
        UInt256 finalTreasuryBalance = _stateProvider.GetBalance(_spec.FeeCollector!);

        UInt256 receivedTipFees = finalCoinbaseBalance - initialCoinbaseBalance;
        UInt256 receivedBaseFees = finalTreasuryBalance - initialTreasuryBalance;

        long gasUsed = 21000;
        UInt256 expectedTipFees = isAnchorTx ? 0 : (UInt256)gasUsed * tipFee;
        UInt256 expectedBaseFees = isAnchorTx ? 0 : (UInt256)gasUsed * baseFee;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receivedTipFees, Is.EqualTo(expectedTipFees), "Transaction did not receive expected tip fees");
            Assert.That(receivedBaseFees, Is.EqualTo(expectedBaseFees), "Transaction did not receive expected base fees");
        }
    }

    [Test]
    public void Check_fees_with_fee_collector_destroy_coinbase_taiko([Values] bool isOntakeEnabled)
    {
        _spec.FeeCollector = TestItem.AddressC;
        _spec.IsOntakeEnabled = isOntakeEnabled;
        byte defaultBaseFeeSharingPct = 25;

        _stateProvider!.CreateAccount(TestItem.AddressB, 100.Ether);

        byte[] byteCode = Prepare.EvmCode
            .PushData(SelfDestructAddress)
            .Op(Instruction.SELFDESTRUCT)
            .Done;

        Transaction tx = Build.A.Transaction
            .WithGasPrice(10)
            .WithMaxFeePerGas(10)
            .WithType(TxType.EIP1559)
            .WithGasLimit(30000000)
            .WithCode(byteCode)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB).TestObject;

        byte[] extraData = new byte[32];
        extraData[31] = defaultBaseFeeSharingPct;

        Block block = Build.A.Block.WithNumber(1)
            .WithBeneficiary(SelfDestructAddress)
            .WithBaseFeePerGas(1)
            .WithTransactions(tx)
            .WithGasLimit(30000000)
            .WithExtraData(extraData)
            .TestObject;

        UInt256 initialTreasuryBalance = _stateProvider.GetBalance(_spec.FeeCollector!);

        FeesTracer tracer = new();

        _transactionProcessor!.SetBlockExecutionContext(new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)));
        _transactionProcessor!.Execute(tx, tracer);

        UInt256 finalTreasuryBalance = _stateProvider.GetBalance(_spec.FeeCollector!);
        UInt256 receivedBaseFees = finalTreasuryBalance - initialTreasuryBalance;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Fees, Is.EqualTo((UInt256)525213));
            Assert.That(tracer.BurntFees, Is.EqualTo((UInt256)58357));
        }

        UInt256 expectedBaseFees = tracer.BurntFees;
        if (isOntakeEnabled)
        {
            expectedBaseFees -= expectedBaseFees * defaultBaseFeeSharingPct / 100;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receivedBaseFees, Is.EqualTo(expectedBaseFees), "Burnt fees should be paid to treasury");

            Assert.That(_stateProvider.AccountExists(SelfDestructAddress), Is.False, "SelfDestructAddress should be destroyed");
            Assert.That(_stateProvider.GetBalance(SelfDestructAddress), Is.EqualTo(UInt256.Zero), "SelfDestructAddress balance should be 0");
        }
    }

    [Test]
    public void Destroyed_gas_beneficiary_of_failed_transaction_is_paid_taiko()
    {
        _spec.FeeCollector = TestItem.AddressC;
        _spec.IsOntakeEnabled = true;
        byte baseFeeSharingPct = 25;

        Address creator = ContractAddress.From(TestItem.AddressA, 0);
        Address beneficiary = ContractAddress.From(creator, 1);

        byte[] selfDestructInitCode = Prepare.EvmCode
            .PushData(beneficiary)
            .Op(Instruction.SELFDESTRUCT)
            .Done;
        byte[] initCode = Prepare.EvmCode
            .Create(selfDestructInitCode, UInt256.Zero)
            .Op(Instruction.POP)
            .Revert(0, 0)
            .Done;

        Transaction tx = Build.A.Transaction
            .WithGasPrice(10)
            .WithMaxFeePerGas(10)
            .WithType(TxType.EIP1559)
            .WithGasLimit(5_000_000)
            .WithCode(initCode)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA).TestObject;

        byte[] extraData = new byte[32];
        extraData[31] = baseFeeSharingPct;

        Block block = Build.A.Block.WithNumber(1)
            .WithBeneficiary(beneficiary)
            .WithBaseFeePerGas(1)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000)
            .WithExtraData(extraData)
            .TestObject;

        FeesTracer feesTracer = new();
        CallOutputTracer callOutputTracer = new();
        _transactionProcessor!.SetBlockExecutionContext(new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)));
        _transactionProcessor!.Execute(tx, new CompositeTxTracer(feesTracer, callOutputTracer));

        UInt256 expectedBeneficiaryBalance = feesTracer.Fees + feesTracer.BurntFees * baseFeeSharingPct / 100;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(callOutputTracer.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(feesTracer.Fees, Is.GreaterThan(UInt256.Zero));
            Assert.That(feesTracer.BurntFees * baseFeeSharingPct / 100, Is.GreaterThan(UInt256.Zero));
            Assert.That(_stateProvider!.GetBalance(beneficiary), Is.EqualTo(expectedBeneficiaryBalance));
        }
    }
}
