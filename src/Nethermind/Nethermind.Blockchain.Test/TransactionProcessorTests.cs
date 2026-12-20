// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Attributes;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Evm.Tracing;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Evm.State;
using NUnit.Framework;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core.Test;

namespace Nethermind.Evm.Test;

[TestFixture(true)]
[TestFixture(false)]
[Todo(Improve.Refactor, "Check why fixture test cases did not work")]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public partial class TransactionProcessorTests(bool eip155Enabled)
{
    private readonly ISpecProvider _specProvider = MainnetSpecProvider.Instance;
    private IEthereumEcdsa _ethereumEcdsa;
    private ITransactionProcessor _transactionProcessor;
    private IWorldState _stateProvider;
    private BlockHeader _baseBlock = null!;
    private IDisposable _stateCloser;

    private static readonly UInt256 AccountBalance = 1.Ether;
    [SetUp]
    public void Setup()
    {
        _stateProvider = TestWorldStateFactory.CreateForTest();
        _stateCloser = _stateProvider.BeginScope(IWorldState.PreGenesis);
        _stateProvider.CreateAccount(TestItem.AddressA, AccountBalance);
        _stateProvider.Commit(_specProvider.GenesisSpec);
        _stateProvider.CommitTree(0);
        _baseBlock = Build.A.BlockHeader.WithStateRoot(_stateProvider.StateRoot).TestObject;

        EthereumCodeInfoRepository codeInfoRepository = new(_stateProvider);
        EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        _transactionProcessor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, _specProvider, _stateProvider, virtualMachine, codeInfoRepository, LimboLogs.Instance);
        _ethereumEcdsa = new EthereumEcdsa(_specProvider.ChainId);
    }

    [TearDown]
    public void Teardown() => _stateCloser.Dispose();

    [Test]
    public void Can_process_simple_transaction()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithGasLimit(100000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.True);
    }

    [Test]
    public void Sets_state_root_on_receipts_before_eip658([Values] bool withStateDiff, [Values] bool withTrace)
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithGasLimit(100000).TestObject;

        ulong blockNumber = eip155Enabled
            ? MainnetSpecProvider.ByzantiumBlockNumber
            : MainnetSpecProvider.ByzantiumBlockNumber - 1;
        Block block = Build.A.Block.WithNumber(blockNumber).WithTransactions(tx).TestObject;

        BlockReceiptsTracer tracer = BuildTracer(tx, withStateDiff, withTrace);
        _ = Execute(tx, block, tracer);

        if (eip155Enabled) // we use eip155 check just as a proxy on 658
        {
            Assert.That(tracer.TxReceipts![0]!.PostTransactionState, Is.Null);
        }
        else
        {
            Assert.That(tracer.TxReceipts![0]!.PostTransactionState, Is.Not.Null);
        }
    }

    [Test]
    public void Can_handle_quick_fail_on_intrinsic_gas()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithGasLimit(20000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [TestCase(ulong.MaxValue - 1, true)]
    [TestCase(ulong.MaxValue, false)]
    public void Can_process_contract_creation_at_nonce_overflow_boundary(ulong nonce, bool executed)
    {
        // EIP-2681 rejects only a transaction nonce of 2^64-1, so 2^64-2 remains usable for contract creation.
        _stateProvider.SetNonce(TestItem.AddressA, nonce);

        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .WithCode(Prepare.EvmCode.Op(Instruction.STOP).Done)
            .WithNonce(nonce)
            .WithGasLimit(gasLimit)
            .TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).WithGasLimit(10 * gasLimit).TestObject;

        TransactionResult result = Execute(tx, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(executed));
            if (executed)
            {
                Assert.That(_stateProvider.GetNonce(TestItem.AddressA), Is.EqualTo(ulong.MaxValue));
            }
            else
            {
                Assert.That(result, Is.EqualTo(TransactionResult.NonceOverflow));
            }
        }
    }

    [Test]
    public void Can_handle_quick_fail_on_missing_sender()
    {
        Transaction tx = Build.A.Transaction.Signed(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithGasLimit(100000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Can_handle_quick_fail_on_non_existing_sender_account()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyB, eip155Enabled).WithGasLimit(100000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Can_handle_quick_fail_on_invalid_nonce()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithGasLimit(100000).WithNonce(100).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Can_handle_quick_fail_on_not_enough_balance_on_intrinsic_gas()
    {
        AccessList.Builder accessListBuilder = new();
        foreach (Address address in TestItem.Addresses)
        {
            accessListBuilder.AddAddress(address);
        }

        Transaction tx = Build.A.Transaction
            .WithGasLimit(GasCostOf.Transaction * 2)
            .WithAccessList(accessListBuilder.Build())
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .TestObject;

        tx.Value = (ulong)(AccountBalance - 3 * GasCostOf.Transaction);

        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.BerlinBlockNumber).WithTransactions(tx).TestObject;

        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Can_handle_quick_fail_on_not_enough_balance_on_reserved_gas_payment()
    {
        Transaction tx = Build.A.Transaction
            .WithGasLimit(GasCostOf.Transaction * 2)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .TestObject;

        tx.Value = AccountBalance - GasCostOf.Transaction;

        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.BerlinBlockNumber).WithTransactions(tx).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Can_handle_quick_fail_when_balance_is_lower_than_fee_cap_times_gas()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .WithMaxPriorityFeePerGas(5.GWei)
            .WithMaxFeePerGas(10.Ether)
            .WithType(TxType.EIP1559)
            .WithGasLimit(100000).TestObject;

        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.LondonBlockNumber).WithTransactions(tx).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Can_handle_quick_fail_on_above_block_gas_limit()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithGasLimit(100000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).WithGasLimit(20000).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Balance_is_not_changed_on_call_and_restore()
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction
            .WithValue(AccountBalance - (UInt256)gasLimit)
            .WithGasPrice(1)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).TestObject;
        Block block = Build.A.Block.WithNumber(1ul).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        _transactionProcessor.CallAndRestore(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        Assert.That(_stateProvider.GetBalance(TestItem.PrivateKeyA.Address), Is.EqualTo(1.Ether));
    }

    [Test]
    public void Account_is_not_created_on_call_and_restore()
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction
            .WithValue(0.Ether)
            .WithGasPrice(1)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyD, eip155Enabled)
            .TestObject;
        Block block = Build.A.Block.WithNumber(1ul).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        Assert.That(_stateProvider.AccountExists(TestItem.PrivateKeyD.Address), Is.False);
        _transactionProcessor.CallAndRestore(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);
        Assert.That(_stateProvider.AccountExists(TestItem.PrivateKeyD.Address), Is.False);
    }

    [Test]
    public void Nonce_is_not_changed_on_call_and_restore()
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithValue(1.Ether - (UInt256)gasLimit).WithGasPrice(1).WithGasLimit(gasLimit).TestObject;
        Block block = Build.A.Block.WithNumber(1ul).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        _transactionProcessor.CallAndRestore(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);
        Assert.That(_stateProvider.GetNonce(TestItem.PrivateKeyA.Address), Is.EqualTo(0ul));
    }

    /// <summary>
    /// eth_call runs with <see cref="ExecutionOptions.SkipValidation"/> and <see cref="ExecutionOptions.BuildUp"/>:
    /// the regular processor runs it, and its changes stay in the world state, neither restored nor committed.
    /// </summary>
    [Test]
    public void Call_without_validation_in_build_up_keeps_uncommitted_changes()
    {
        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressB).WithValue(1).WithGasPrice(1).WithGasLimit(21000)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).TestObject;
        Block block = Build.A.Block.WithNumber(1ul).WithTransactions(tx).TestObject;
        Snapshot snapshot = _stateProvider.TakeSnapshot();

        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)));
        TransactionResult result = _transactionProcessor.Process(tx, NullTxTracer.Instance, ExecutionOptions.SkipValidation | ExecutionOptions.BuildUp);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetNonce(TestItem.AddressA), Is.EqualTo(1ul), "the system processor does not increment the nonce");
            Assert.That(_stateProvider.GetBalance(TestItem.AddressB), Is.EqualTo(UInt256.One), "the value transfer is not restored");
        }

        _stateProvider.Restore(snapshot);
        Assert.That(_stateProvider.GetNonce(TestItem.AddressA), Is.EqualTo(0ul), "the changes are not committed");
    }

    [Test]
    public void Call_without_validation_completes_when_the_sender_self_destructs()
    {
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.LondonBlockNumber).TestObject;
        IReleaseSpec spec = _specProvider.GetSpec(block.Header);
        _stateProvider.InsertCode(TestItem.AddressA, Prepare.EvmCode.Op(Instruction.ADDRESS).Op(Instruction.SELFDESTRUCT).Done, spec);
        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressA).WithGasPrice(1).WithGasLimit(100_000)
            .WithSenderAddress(TestItem.AddressA).TestObject;

        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, spec));
        TransactionResult result = _transactionProcessor.Process(tx, NullTxTracer.Instance, ExecutionOptions.SkipValidation | ExecutionOptions.BuildUp);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.AccountExists(TestItem.AddressA), Is.False);
        }
    }

    [Test]
    public void Call_without_validation_refunds_a_sender_whose_self_destruct_was_reverted()
    {
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.LondonBlockNumber).TestObject;
        IReleaseSpec spec = _specProvider.GetSpec(block.Header);
        _stateProvider.InsertCode(TestItem.AddressA, Prepare.EvmCode.Op(Instruction.ADDRESS).Op(Instruction.SELFDESTRUCT).Done, spec);
        _stateProvider.CreateAccount(TestItem.AddressC, UInt256.Zero);
        _stateProvider.InsertCode(TestItem.AddressC, Prepare.EvmCode.Call(TestItem.AddressA, 50_000).PushData(0).PushData(0).Op(Instruction.REVERT).Done, spec);
        Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithGasPrice(1).WithGasLimit(100_000)
            .WithSenderAddress(TestItem.AddressA).TestObject;
        CallOutputTracer tracer = new();

        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, spec));
        TransactionResult result = _transactionProcessor.Process(tx, tracer, ExecutionOptions.SkipValidation | ExecutionOptions.BuildUp);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.AccountExists(TestItem.AddressA), Is.True);
            Assert.That(_stateProvider.GetBalance(TestItem.AddressA), Is.EqualTo(AccountBalance - tracer.GasSpent));
        }
    }

    [Test]
    public void Can_estimate_with_value([Values] bool systemUser)
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction.WithValue(ulong.MaxValue).WithGasLimit(gasLimit)
            .WithSenderAddress(systemUser ? Address.SystemUser : TestItem.AddressA).TestObject;
        Block block = Build.A.Block.WithParent(_baseBlock).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        CallOutputTracer tracer = new();
        TransactionResult result = _transactionProcessor.CallAndRestore(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);

        if (!systemUser)
        {
            Assert.That(result, Is.EqualTo(TransactionResult.InsufficientMaxFeePerGasForSenderBalance));
        }
        else
        {
            Assert.That(tracer.GasSpent, Is.EqualTo(21000ul));
        }
    }

    [TestCaseSource(nameof(EstimateWithHighTxValueTestCases))]
    public ulong Should_not_estimate_tx_with_high_value(UInt256 txValue)
    {
        ulong gasLimit = 100000ul;

        Transaction tx = Build.A.Transaction
            .WithValue(txValue)
            .WithGasPrice(0)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .TestObject;
        Block block = Build.A.Block.WithNumber(1ul).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        GasEstimation estimation = Estimate(tx, block);
        ulong estimate = estimation.Gas;
        string? err = estimation.Error;

        if (txValue == AccountBalance)
        {
            // Gas price is zero so no gas payment is needed; sending the full balance as value is valid.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(err, Is.Null);
                Assert.That(estimate, Is.EqualTo(GasCostOf.Transaction));
            }
        }
        else if (txValue + (UInt256)gasLimit > AccountBalance)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(err, Does.StartWith(TxErrorMessages.InsufficientFundsForGas), "the unpriced transfer is rejected by the processor's balance check");
                Assert.That(estimation.RejectedGasLimit, Is.EqualTo(gasLimit), "rejected at the requested gas limit");
            }
        }
        else
        {
            Assert.That(err, Is.Null); // Should succeed
        }

        return estimate;
    }

    public static IEnumerable<TestCaseData> EstimateWithHighTxValueTestCases
    {
        get
        {
            UInt256 gasLimit = 100000;
            yield return new TestCaseData((UInt256)1)
            { TestName = "Sanity check", ExpectedResult = GasCostOf.Transaction };
            yield return new TestCaseData(AccountBalance - 1 - gasLimit)
            { TestName = "Less than account balance", ExpectedResult = GasCostOf.Transaction };
            yield return new TestCaseData(AccountBalance - GasCostOf.Transaction - gasLimit)
            { TestName = "Account balance - tx cost", ExpectedResult = GasCostOf.Transaction };
            yield return new TestCaseData(AccountBalance - GasCostOf.Transaction - gasLimit + 1)
            { TestName = "More than (account balance - tx cost)", ExpectedResult = GasCostOf.Transaction };
            yield return new TestCaseData(AccountBalance)
            { TestName = "Exactly account balance", ExpectedResult = GasCostOf.Transaction };

            yield return new TestCaseData(AccountBalance + 1)
            { TestName = "More than account balance", ExpectedResult = 0ul };
            yield return new TestCaseData((UInt256)ulong.MaxValue - gasLimit)
            { TestName = "Max value possible", ExpectedResult = 0ul };
        }
    }


    [Test]
    public void Should_reject_tx_with_high_max_fee_per_gas([Values(562949953421312ul, 562949953421311ul)] ulong topDigit)
    {
        Transaction tx = Build.A.Transaction.WithMaxFeePerGas(new(0, 0, 0, topDigit)).WithGasLimit(32768)
            .WithType(TxType.EIP1559).WithValue(0)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .TestObject;

        ulong blockNumber = MainnetSpecProvider.LondonBlockNumber;
        Block block = Build.A.Block.WithNumber(blockNumber).WithTransactions(tx).TestObject;
        TransactionResult result = Execute(tx, block);
        Assert.That(result.TransactionExecuted, Is.False);
    }

    [TestCase]
    public void Can_estimate_simple()
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithGasLimit(gasLimit).TestObject;
        Block block = Build.A.Block.WithParent(_baseBlock).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        CallOutputTracer tracer = new();
        _transactionProcessor.CallAndRestore(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);
        GasEstimation estimation = Estimate(tx, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.GasSpent, Is.EqualTo(21000ul));
            Assert.That(estimation.Gas, Is.EqualTo(21000ul));
            Assert.That(estimation.Error, Is.Null);
        }
    }

    [TestCase]
    public void Can_estimate_with_refund()
    {
        byte[] initByteCode = Prepare.EvmCode
            .PushData(1)
            .PushData(1)
            .Op(Instruction.SSTORE)
            .PushData(0)
            .PushData(1)
            .Op(Instruction.SSTORE)
            .Op(Instruction.STOP)
            .Done;

        ulong gasLimit = 100000ul;

        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithCode(initByteCode).WithGasLimit(gasLimit).TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.MuirGlacierBlockNumber).WithTransactions(tx).WithGasLimit(2ul * gasLimit).TestObject;

        CallOutputTracer tracer = new();
        _transactionProcessor.CallAndRestore(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);
        GasEstimation estimation = Estimate(tx, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.GasSpent, Is.EqualTo(54764ul), "gas used after the refund");
            Assert.That(tracer.MaxUsedGas, Is.EqualTo(73964ul), "peak gas before the refund");
            Assert.That(estimation.Gas, Is.EqualTo(75465ul), "lowest gas limit the refunded transaction succeeds with");
            Assert.That(estimation.Error, Is.Null);
        }

        ConfirmEnoughEstimate(tx, block, estimation.Gas);
    }


    [Test(Description = "Since the second call is a CREATE operation it has intrinsic gas of 21000 + 32000 + data")]
    public void Can_estimate_with_destroy_refund_and_below_intrinsic_pre_berlin()
    {
        byte[] initByteCode = Prepare.EvmCode.ForInitOf(Prepare.EvmCode.PushData(Address.Zero).Op(Instruction.SELFDESTRUCT).Done).Done;
        Address contractAddress = ContractAddress.From(TestItem.PrivateKeyA.Address, 0);

        byte[] byteCode = Prepare.EvmCode
            .Call(contractAddress, 46179)
            .Op(Instruction.STOP).Done;

        ulong gasLimit = 100000ul;

        Transaction initTx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithCode(initByteCode).WithGasLimit(gasLimit).TestObject;
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithCode(byteCode).WithGasLimit(gasLimit).WithNonce(1ul).TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.MuirGlacierBlockNumber).WithTransactions(tx).WithGasLimit(2ul * gasLimit).TestObject;

        IReleaseSpec releaseSpec = MuirGlacier.Instance;
        BlockExecutionContext blkCtx = new(block.Header, releaseSpec);
        TransactionResult initResult = _transactionProcessor.Execute(initTx, blkCtx, NullTxTracer.Instance);

        CallOutputTracer tracer = new();
        _transactionProcessor.CallAndRestore(tx, blkCtx, tracer);
        GasEstimation estimation = Estimate(tx, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.GasSpent, Is.EqualTo(35228ul), "gas used after the selfdestruct refund");
            Assert.That(estimation.Gas, Is.EqualTo(54225ul), "lowest gas limit the call succeeds with");
            Assert.That(estimation.Error, Is.Null);
        }

        ConfirmEnoughEstimate(tx, block, estimation.Gas);
    }

    private GasEstimation Estimate(Transaction tx, Block block) =>
        new GasEstimator(_transactionProcessor, _stateProvider).Estimate(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), errorMargin: 0);

    private void ConfirmEnoughEstimate(Transaction tx, Block block, ulong estimate)
    {
        BlockExecutionContext blkCtx = new(block.Header, _specProvider.GetSpec(block.Header));

        CallOutputTracer outputTracer = new();
        tx.GasLimit = estimate;
        _transactionProcessor.CallAndRestore(tx, blkCtx, outputTracer);
        Assert.That(outputTracer.StatusCode, Is.EqualTo(StatusCode.Success), $"transaction should succeed at the estimate ({estimate})");

        outputTracer = new CallOutputTracer();
        tx.GasLimit = Math.Min(estimate - 1, estimate * 63 / 64);
        _transactionProcessor.CallAndRestore(tx, blkCtx, outputTracer);
        Assert.That(outputTracer.StatusCode, Is.EqualTo(StatusCode.Failure), $"transaction should fail below the estimate ({tx.GasLimit})");
    }

    [TestCase]
    public void Can_estimate_with_stipend()
    {
        byte[] initByteCode = Prepare.EvmCode
            .CallWithValue(Address.Zero, 0, 1)
            .Op(Instruction.STOP)
            .Done;

        ulong gasLimit = 100000ul;

        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithCode(initByteCode).WithGasLimit(gasLimit).TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.MuirGlacierBlockNumber).WithTransactions(tx).WithGasLimit(2ul * gasLimit).TestObject;

        IReleaseSpec releaseSpec = MuirGlacier.Instance;
        BlockExecutionContext blkCtx = new(block.Header, releaseSpec);

        CallOutputTracer tracer = new();
        _transactionProcessor.CallAndRestore(tx, blkCtx, tracer);
        GasEstimation estimation = Estimate(tx, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.GasSpent, Is.EqualTo(85669ul), "gas used with the stipend returned");
            Assert.That(estimation.Gas, Is.EqualTo(87969ul), "lowest gas limit the value call succeeds with");
            Assert.That(estimation.Error, Is.Null);
        }

        ConfirmEnoughEstimate(tx, block, estimation.Gas);
    }

    [TestCase]
    public void Can_estimate_with_stipend_and_refund()
    {
        byte[] initByteCode = Prepare.EvmCode
            .CallWithValue(Address.Zero, 0, 1)
            .PushData(1)
            .PushData(1)
            .Op(Instruction.SSTORE)
            .PushData(0)
            .PushData(1)
            .Op(Instruction.SSTORE)
            .Op(Instruction.STOP)
            .Done;

        ulong gasLimit = 200000ul;

        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithCode(initByteCode).WithGasLimit(gasLimit).TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.MuirGlacierBlockNumber).WithTransactions(tx).WithGasLimit(2ul * gasLimit).TestObject;

        IReleaseSpec releaseSpec = _specProvider.GetSpec(block.Header);
        BlockExecutionContext blkCtx = new(block.Header, releaseSpec);

        CallOutputTracer tracer = new();
        _transactionProcessor.CallAndRestore(tx, blkCtx, tracer);
        GasEstimation estimation = Estimate(tx, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.GasSpent, Is.EqualTo(87429ul), "gas used after the refund");
            Assert.That(estimation.Gas, Is.EqualTo(108130ul), "lowest gas limit the refunded value call succeeds with");
            Assert.That(estimation.Error, Is.Null);
        }

        ConfirmEnoughEstimate(tx, block, estimation.Gas);
    }

    [TestCase]
    public void Can_estimate_with_single_call()
    {
        byte[] initByteCode = Prepare.EvmCode
            .ForInitOf(Bytes.FromHexString("6000")).Done;

        Address contractAddress = ContractAddress.From(TestItem.PrivateKeyA.Address, 0);

        byte[] byteCode = Prepare.EvmCode
            .Call(contractAddress, 46179).Done;

        ulong gasLimit = 100000ul;

        Transaction initTx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithCode(initByteCode).WithGasLimit(gasLimit).TestObject;
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithCode(byteCode).WithGasLimit(gasLimit).WithNonce(1ul).TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.MuirGlacierBlockNumber).WithTransactions(tx).WithGasLimit(2ul * gasLimit).TestObject;

        IReleaseSpec releaseSpec = _specProvider.GetSpec(block.Header);
        BlockExecutionContext blkCtx = new(block.Header, releaseSpec);
        _transactionProcessor.Execute(initTx, blkCtx, NullTxTracer.Instance);

        CallOutputTracer tracer = new();
        _transactionProcessor.CallAndRestore(tx, blkCtx, tracer);
        GasEstimation estimation = Estimate(tx, block);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.GasSpent, Is.EqualTo(54224ul), "gas used by the call");
            Assert.That(estimation.Gas, Is.EqualTo(54224ul), "lowest gas limit the call succeeds with");
            Assert.That(estimation.Error, Is.Null);
        }

        ConfirmEnoughEstimate(tx, block, estimation.Gas);
    }

    [TestCase]
    public void Disables_Eip158_for_system_transactions()
    {
        ulong blockNumber = MainnetSpecProvider.SpuriousDragonBlockNumber + 1;

        _stateProvider.CreateAccount(TestItem.PrivateKeyA.Address, 0.Ether);
        IReleaseSpec spec = _specProvider.GetSpec((ForkActivation)blockNumber);
        _stateProvider.Commit(spec);
        Transaction tx = Build.A.SystemTransaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .WithGasPrice(0)
            .WithValue(0)
            .TestObject;

        Block block = Build.A.Block.WithNumber(blockNumber).WithTransactions(tx).TestObject;

        BlockReceiptsTracer tracer = BuildTracer(tx, false, false);
        Execute(tx, block, tracer);
        Assert.That(_stateProvider.AccountExists(tx.SenderAddress!), Is.True);
    }

    [TestCase]
    public void Balance_is_changed_on_buildup_and_restored()
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithValue(0).WithGasPrice(1).WithGasLimit(gasLimit).TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.ByzantiumBlockNumber).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        Snapshot state = _stateProvider.TakeSnapshot();
        _transactionProcessor.BuildUp(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);
        Assert.That(_stateProvider.GetBalance(TestItem.PrivateKeyA.Address), Is.EqualTo(AccountBalance - GasCostOf.Transaction));

        _stateProvider.Restore(state);
        Assert.That(_stateProvider.GetBalance(TestItem.PrivateKeyA.Address), Is.EqualTo(AccountBalance));
    }

    [TestCase]
    public void Account_is_not_created_on_buildup_and_restore()
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction
            .WithValue(0.Ether)
            .WithGasPrice(1)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyD, eip155Enabled)
            .TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.ByzantiumBlockNumber).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        Assert.That(_stateProvider.AccountExists(TestItem.PrivateKeyD.Address), Is.False);
        Snapshot state = _stateProvider.TakeSnapshot();
        _transactionProcessor.BuildUp(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);
        Assert.That(_stateProvider.AccountExists(TestItem.PrivateKeyD.Address), Is.True);
        _stateProvider.Restore(state);
        Assert.That(_stateProvider.AccountExists(TestItem.PrivateKeyD.Address), Is.False);
    }

    [Test]
    public void Empty_recipient_is_removed_on_buildup_only_with_eip158([Values] bool eip158Enabled)
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction
            .WithTo(TestItem.AddressB)
            .WithValue(0)
            .WithGasPrice(1)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.ByzantiumBlockNumber).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;
        IReleaseSpec spec = new OverridableReleaseSpec(Byzantium.Instance) { IsEip158Enabled = eip158Enabled };

        TransactionResult result = _transactionProcessor.BuildUp(tx, new BlockExecutionContext(block.Header, spec), NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.AccountExists(TestItem.AddressB), Is.EqualTo(!eip158Enabled));
        }
    }

    [TestCase]
    public void Nonce_is_not_changed_on_buildup_and_restore()
    {
        ulong gasLimit = 100000ul;
        Transaction tx = Build.A.Transaction
            .WithValue(AccountBalance - (UInt256)gasLimit)
            .WithGasPrice(1)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.ByzantiumBlockNumber).WithTransactions(tx).WithGasLimit(gasLimit).TestObject;

        Snapshot state = _stateProvider.TakeSnapshot();
        _transactionProcessor.BuildUp(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);
        Assert.That(_stateProvider.GetNonce(TestItem.PrivateKeyA.Address), Is.EqualTo(1ul));
        _stateProvider.Restore(state);
        Assert.That(_stateProvider.GetNonce(TestItem.PrivateKeyA.Address), Is.EqualTo(0ul));
    }

    [TestCase]
    public void State_changed_twice_in_buildup_should_have_correct_gas_cost()
    {
        ulong gasLimit = 100000ul;
        Transaction tx1 = Build.A.Transaction
            .WithValue(0).WithGasPrice(1).WithGasLimit(GasCostOf.Transaction)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .TestObject;
        Transaction tx2 = Build.A.Transaction
            .WithValue(0).WithNonce(1ul).WithGasPrice(1).WithGasLimit(GasCostOf.Transaction)
            .SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .TestObject;
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.ByzantiumBlockNumber).WithTransactions(tx1, tx2).WithGasLimit(gasLimit).TestObject;

        Snapshot state = _stateProvider.TakeSnapshot();
        BlockExecutionContext blkCtx = new(block.Header, _specProvider.GetSpec(block.Header));
        _transactionProcessor.BuildUp(tx1, blkCtx, NullTxTracer.Instance);
        Assert.That(_stateProvider.GetBalance(TestItem.PrivateKeyA.Address), Is.EqualTo(AccountBalance - GasCostOf.Transaction));

        _transactionProcessor.BuildUp(tx2, blkCtx, NullTxTracer.Instance);
        Assert.That(_stateProvider.GetBalance(TestItem.PrivateKeyA.Address), Is.EqualTo(AccountBalance - GasCostOf.Transaction * 2));

        _stateProvider.Restore(state);
        Assert.That(_stateProvider.GetBalance(TestItem.PrivateKeyA.Address), Is.EqualTo(AccountBalance));
    }

    private BlockReceiptsTracer BuildTracer(Transaction tx, bool stateDiff, bool trace)
    {
        ParityTraceTypes types = ParityTraceTypes.None;
        if (stateDiff)
        {
            types |= ParityTraceTypes.StateDiff;
        }

        if (trace)
        {
            types |= ParityTraceTypes.Trace;
        }

        IBlockTracer otherTracer = types != ParityTraceTypes.None ? new ParityLikeBlockTracer(tx.Hash!, ParityTraceTypes.Trace | ParityTraceTypes.StateDiff) : NullBlockTracer.Instance;
        BlockReceiptsTracer tracer = new();
        tracer.SetOtherTracer(otherTracer);
        return tracer;
    }

    private TransactionResult Execute(Transaction tx, Block block, BlockReceiptsTracer? tracer = null)
    {
        tracer?.StartNewBlockTrace(block);
        tracer?.StartNewTxTrace(tx);
        TransactionResult result = _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer ?? NullTxTracer.Instance);
        if (result)
        {
            tracer?.EndTxTrace();
            tracer?.EndBlockTrace();
        }

        return result;
    }

    [Test]
    public void Warmup_does_not_update_SpentGas()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .WithGasLimit(100000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;

        // Use a sentinel value because the SpentGas getter returns GasLimit when _spentGas is 0
        const long sentinel = 42;
        tx.SpentGas = sentinel;

        _transactionProcessor.Warmup(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        Assert.That(tx.SpentGas, Is.EqualTo(sentinel), "Warmup must not modify tx.SpentGas");
    }

    // Warmup runs in a throwaway scope with real fee and nonce semantics: a same-sender
    // successor must see the bumped nonce and debited balance or it warms the wrong state
    // (a deploy chain would compute wrong CREATE addresses).
    [Test]
    public void Warmup_increments_sender_nonce_in_the_warm_scope()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .WithGasLimit(100000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;

        ulong nonceBefore = _stateProvider.GetNonce(TestItem.AddressA);

        _transactionProcessor.Warmup(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        Assert.That(_stateProvider.GetNonce(TestItem.AddressA), Is.EqualTo(nonceBefore + 1), "Warmup must bump the nonce so same-sender successors warm the right state");
    }

    [Test]
    public void Warmup_deducts_sender_balance_in_the_warm_scope()
    {
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .WithGasLimit(100000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;

        UInt256 balanceBefore = _stateProvider.GetBalance(TestItem.AddressA);

        _transactionProcessor.Warmup(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        Assert.That(_stateProvider.GetBalance(TestItem.AddressA), Is.LessThan(balanceBefore), "Warmup must debit gas so same-sender successors warm the right state");
    }

    [Test]
    public void Recording_decorator_sees_gas_purchase_and_nonce_bump()
    {
        SenderWriteRecorder recorder = new(_stateProvider, TestItem.AddressA);
        ITransactionProcessor processor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, _specProvider, recorder,
            new EthereumVirtualMachine(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance), new EthereumCodeInfoRepository(recorder), LimboLogs.Instance);
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithValue(0).WithGasPrice(1).WithGasLimit(100000).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).TestObject;

        TransactionResult result = processor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(recorder.Writes, Is.EqualTo(new[] { "SubtractFromBalanceAndSetNonce", "SubtractFromBalance 100000", "SetNonce 1", "AddToBalance 79000" }));
            Assert.That(_stateProvider.GetBalance(TestItem.AddressA), Is.EqualTo(AccountBalance - GasCostOf.Transaction));
            Assert.That(_stateProvider.GetNonce(TestItem.AddressA), Is.EqualTo(1));
        }
    }

    [Test]
    public void Gas_purchase_of_a_wrong_nonce_transaction_is_applied_once()
    {
        const ulong gasLimit = 100000;
        Transaction wrongNonce = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithNonce(1).WithValue(0).WithGasPrice(1).WithGasLimit(gasLimit).TestObject;
        Transaction next = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled).WithNonce(0).WithValue(0).WithGasPrice(1).WithGasLimit(gasLimit).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(wrongNonce, next).WithGasLimit(10 * gasLimit).TestObject;
        BlockExecutionContext context = new(block.Header, _specProvider.GetSpec(block.Header));

        TransactionResult wrongNonceResult = _transactionProcessor.BuildUp(wrongNonce, context, NullTxTracer.Instance);
        UInt256 balanceAfterWrongNonce = _stateProvider.GetBalance(TestItem.AddressA);
        TransactionResult nextResult = _transactionProcessor.BuildUp(next, context, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrongNonceResult.Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooHigh));
            Assert.That(balanceAfterWrongNonce, Is.EqualTo(AccountBalance - gasLimit));
            Assert.That(nextResult.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetBalance(TestItem.AddressA), Is.EqualTo(AccountBalance - gasLimit - GasCostOf.Transaction));
            Assert.That(_stateProvider.GetNonce(TestItem.AddressA), Is.EqualTo(1));
        }
    }

    [Test]
    public void Failed_call_keeps_gas_purchase_and_nonce_and_pays_fees([Values] bool reverts, [Values] bool withStateDiff)
    {
        Block block = Build.A.Block.WithNumber(MainnetSpecProvider.LondonBlockNumber).WithBeneficiary(TestItem.AddressD).TestObject;
        IReleaseSpec spec = _specProvider.GetSpec(block.Header);
        byte[] code = reverts
            ? Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done
            : Prepare.EvmCode.Op(Instruction.INVALID).Done;
        _stateProvider.CreateAccount(TestItem.AddressC, UInt256.Zero);
        _stateProvider.InsertCode(TestItem.AddressC, code, spec);
        _stateProvider.Commit(spec);
        Transaction tx = Build.A.Transaction.SignedAndResolved(_ethereumEcdsa, TestItem.PrivateKeyA, eip155Enabled)
            .WithTo(TestItem.AddressC).WithValue(1.GWei).WithGasPrice(1).WithGasLimit(100_000).TestObject;
        BlockReceiptsTracer tracer = BuildTracer(tx, withStateDiff, trace: false);

        TransactionResult result = Execute(tx, block, tracer);

        UInt256 fee = tracer.TxReceipts[0].GasUsed;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.TxReceipts[0].StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(fee, reverts ? Is.LessThan((UInt256)tx.GasLimit) : Is.EqualTo((UInt256)tx.GasLimit));
            Assert.That(_stateProvider.GetNonce(TestItem.AddressA), Is.EqualTo(1));
            Assert.That(_stateProvider.GetBalance(TestItem.AddressA), Is.EqualTo(AccountBalance - fee));
            Assert.That(_stateProvider.GetBalance(TestItem.AddressC), Is.EqualTo(UInt256.Zero));
            Assert.That(_stateProvider.GetBalance(TestItem.AddressD), Is.EqualTo(fee));
        }
    }

    private sealed class SenderWriteRecorder(IWorldState state, Address sender) : WorldStateDecorator(state)
    {
        public List<string> Writes { get; } = [];

        public override void SubtractFromBalanceAndSetNonce(Address address, in UInt256 balanceChange, ulong nonce, IReleaseSpec spec)
        {
            if (address == sender) Writes.Add(nameof(SubtractFromBalanceAndSetNonce));
            base.SubtractFromBalanceAndSetNonce(address, in balanceChange, nonce, spec);
        }

        public override void SubtractFromBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
        {
            if (address == sender) Writes.Add($"{nameof(SubtractFromBalance)} {balanceChange}");
            base.SubtractFromBalance(address, in balanceChange, spec, out oldBalance);
        }

        public override void AddToBalance(Address address, in UInt256 balanceChange, IReleaseSpec spec, out UInt256 oldBalance)
        {
            if (address == sender) Writes.Add($"{nameof(AddToBalance)} {balanceChange}");
            base.AddToBalance(address, in balanceChange, spec, out oldBalance);
        }

        public override void SetNonce(Address address, in ulong nonce)
        {
            if (address == sender) Writes.Add($"{nameof(SetNonce)} {nonce}");
            base.SetNonce(address, in nonce);
        }
    }
}
