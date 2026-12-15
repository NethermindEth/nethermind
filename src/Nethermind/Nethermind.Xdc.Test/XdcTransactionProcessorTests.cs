// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Xdc.Contracts;
using Nethermind.Xdc.Spec;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Xdc.Test;

internal class XdcTransactionProcessorTests
{
    private IXdcReleaseSpec _spec;
    private ISpecProvider _specProvider;
    private IWorldState? _stateProvider;
    private IDisposable _worldStateCloser;
    private IMasternodeVotingContract _masternodeVotingContract;
    private TestXdcTransactionProcessor? _transactionProcessor;

    private static readonly UInt256 AccountBalance = 1.Ether;

    [SetUp]
    public void Setup()
    {
        _spec = Substitute.For<IXdcReleaseSpec>();
        _specProvider = Substitute.For<ISpecProvider>();
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(_spec);
        _specProvider.GenesisSpec.Returns(_spec);

        _stateProvider = TestWorldStateFactory.CreateForTest();
        _worldStateCloser = _stateProvider.BeginScope(IWorldState.PreGenesis);
        _stateProvider.CreateAccount(TestItem.AddressA, AccountBalance);
        _stateProvider.Commit(_spec);
        _stateProvider.CommitTree(0);

        _masternodeVotingContract = Substitute.For<IMasternodeVotingContract>();

        EthereumCodeInfoRepository codeInfoRepository = new(_stateProvider);
        EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        _transactionProcessor = new TestXdcTransactionProcessor(
            BlobBaseFeeCalculator.Instance,
            _specProvider,
            _stateProvider,
            virtualMachine,
            codeInfoRepository,
            LimboLogs.Instance,
            _masternodeVotingContract);
    }

    [TearDown]
    public void TearDown() =>
        _worldStateCloser.Dispose();

    [Test]
    public void ContainsBlacklistedAddressError_does_not_alias_a_core_error() =>
        Assert.That(Enum.IsDefined(XdcTransactionResult.ContainsBlacklistedAddressError), Is.False);

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void PayFees_IsTipTrc21FeeEnabled_ShouldPayFeesToTheCorrectAddress(
        bool tipTrc21FeeEnabled,
        bool isEip1559Enabled)
    {
        _spec.IsTipTrc21FeeEnabled.Returns(tipTrc21FeeEnabled);
        _spec.IsEip1559Enabled.Returns(isEip1559Enabled);

        ulong spentGas = 21000;
        UInt256 premiumPerGas = 9;
        UInt256 blobBaseFee = 0;
        Address beneficiaryAddress = TestItem.AddressB;
        Address ownerAddress = TestItem.AddressD;

        _stateProvider!.CreateAccount(beneficiaryAddress, AccountBalance);
        _stateProvider.CreateAccount(ownerAddress, UInt256.Zero);

        _masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), beneficiaryAddress)
            .Returns(ownerAddress);

        Transaction tx = Build.A.Transaction
            .WithMaxFeePerGas(10)
            .WithMaxPriorityFeePerGas(9)
            .WithGasLimit(21000)
            .WithType(isEip1559Enabled ? TxType.EIP1559 : TxType.Legacy)
            .TestObject;

        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithNumber(1)
            .WithBaseFee(1)
            .TestObject;
        header.Beneficiary = beneficiaryAddress;

        TransactionSubstate substate = default;

        _transactionProcessor!.SetBlockExecutionContext(header);

        FeesTracer tracer = new();
        UInt256 initialBeneficiaryBalance = _stateProvider.GetBalance(beneficiaryAddress);
        UInt256 initialOwnerBalance = _stateProvider.GetBalance(ownerAddress);

        _transactionProcessor!.TestPayFees(tx, header, _spec, tracer, substate, spentGas, premiumPerGas, tx.CalculateEffectiveGasPrice(_spec.IsEip1559Enabled, header.BaseFeePerGas), blobBaseFee, StatusCode.Success);

        UInt256 finalBeneficiaryBalance = _stateProvider.GetBalance(beneficiaryAddress);
        UInt256 finalOwnerBalance = _stateProvider.GetBalance(ownerAddress);
        UInt256 beneficiaryReceivedFees = finalBeneficiaryBalance - initialBeneficiaryBalance;
        UInt256 ownerReceivedFees = finalOwnerBalance - initialOwnerBalance;

        if (tipTrc21FeeEnabled)
        {
            UInt256 effectiveGasPrice = tx.CalculateEffectiveGasPrice(_spec.IsEip1559Enabled, header.BaseFeePerGas);
            UInt256 expectedFees = effectiveGasPrice * spentGas;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ownerReceivedFees, Is.EqualTo(expectedFees));
                Assert.That(beneficiaryReceivedFees, Is.EqualTo(UInt256.Zero));
            }
        }
        else
        {
            UInt256 expectedFees = premiumPerGas * spentGas;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(beneficiaryReceivedFees, Is.EqualTo(expectedFees));
                Assert.That(ownerReceivedFees, Is.EqualTo(UInt256.Zero));
            }
        }
    }

    // A randomize transaction reaches PayFees and must pay nobody; a sign transaction is routed to
    // ExecuteSpecialTransaction long before, and is covered here only against a future routing change.
    // The transaction carries a tip - without one the premium is zero and paying the fee out looks the
    // same as burning it, which is what hid this from the mixed-client network.
    // Every combination is worth running: the guard must hold whatever the spec, the fee regime and the
    // transaction type say, including a 1559 transaction on a pre-1559 spec that the validator would
    // reject upstream.
    [Test]
    public void PayFees_SignOrRandomizeTransaction_PaysNobody(
        [Values] bool eip1559Enabled,
        [Values] bool eip1559Tx,
        [Values] bool tipTrc21FeeEnabled,
        [Values] bool toBlockSigner)
    {
        Address blockSigner = TestItem.AddressE;
        Address randomize = TestItem.AddressC;
        Address beneficiary = TestItem.AddressB;
        Address owner = TestItem.AddressD;

        _spec.IsTipTrc21FeeEnabled.Returns(tipTrc21FeeEnabled);
        _spec.IsEip1559Enabled.Returns(eip1559Enabled);
        _spec.RandomizeSMCBinary.Returns(randomize);
        _spec.BlockSignerContract.Returns(blockSigner);

        _stateProvider!.CreateAccount(beneficiary, AccountBalance);
        _stateProvider.CreateAccount(owner, UInt256.Zero);
        _masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), beneficiary).Returns(owner);

        UInt256 gasPrice = 2 * (UInt256)XdcBaseFeeCalculator.BaseFee;
        UInt256 baseFee = eip1559Enabled ? (UInt256)XdcBaseFeeCalculator.BaseFee : UInt256.Zero;

        Transaction tx = Build.A.Transaction
            .WithTo(toBlockSigner ? blockSigner : randomize)
            .WithGasPrice(gasPrice)
            .WithMaxFeePerGas(gasPrice)
            .WithMaxPriorityFeePerGas((UInt256)XdcBaseFeeCalculator.BaseFee)
            .WithGasLimit(100000)
            .WithType(eip1559Tx ? TxType.EIP1559 : TxType.Legacy)
            .TestObject;

        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithNumber(1)
            .WithBaseFee(baseFee)
            .TestObject;
        header.Beneficiary = beneficiary;

        _transactionProcessor!.SetBlockExecutionContext(header);

        UInt256 beneficiaryBefore = _stateProvider.GetBalance(beneficiary);
        UInt256 ownerBefore = _stateProvider.GetBalance(owner);

        // Pre-1559 the whole gas price is the miner's premium; after it, whatever is left above the base fee.
        UInt256 premiumPerGas = gasPrice - baseFee;

        _transactionProcessor.TestPayFees(tx, header, _spec, new FeesTracer(), default, 21046,
            premiumPerGas,
            tx.CalculateEffectiveGasPrice(eip1559Enabled, header.BaseFeePerGas), UInt256.Zero, StatusCode.Success);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetBalance(beneficiary), Is.EqualTo(beneficiaryBefore), "block beneficiary was paid");
            Assert.That(_stateProvider.GetBalance(owner), Is.EqualTo(ownerBefore), "candidate owner was paid");
        }
    }

    [TestCase(true, true, 0L, true, TestName = "Randomize transaction below the base fee is exempt from the floor")]
    [TestCase(true, true, 1000000000L, true, TestName = "Randomize transaction below the base fee but non-zero is charged at its own price")]
    [TestCase(true, true, XdcBaseFeeCalculator.BaseFee, true, TestName = "Randomize transaction at the base fee is charged")]
    [TestCase(true, true, 2 * XdcBaseFeeCalculator.BaseFee, true, TestName = "Randomize transaction above the base fee is charged")]
    [TestCase(true, false, 0L, false, TestName = "Ordinary transaction below the base fee is rejected")]
    [TestCase(true, false, 1000000000L, false, TestName = "Ordinary transaction below the base fee but non-zero is rejected")]
    [TestCase(true, false, XdcBaseFeeCalculator.BaseFee, true, TestName = "Ordinary transaction at the base fee is charged")]
    [TestCase(true, false, 2 * XdcBaseFeeCalculator.BaseFee, true, TestName = "Ordinary transaction above the base fee is charged")]
    // Before EIP-1559 there is no floor to waive, so a randomize transaction is charged like any other.
    [TestCase(false, true, 0L, true, TestName = "Pre-1559 randomize transaction with no gas price is free")]
    [TestCase(false, true, XdcBaseFeeCalculator.BaseFee, true, TestName = "Pre-1559 randomize transaction is charged")]
    [TestCase(false, false, XdcBaseFeeCalculator.BaseFee, true, TestName = "Pre-1559 ordinary transaction is charged")]
    public void BuyGas_RandomizeTransaction_IsExemptFromFeeFloorButPaysForGas(
        bool eip1559Enabled,
        bool toRandomizeContract,
        long gasPrice,
        bool expectedToBeCharged)
    {
        const long gasLimit = 100000;
        Address randomizeContract = TestItem.AddressC;

        // A concrete spec, not a substitute: the processor casts to XdcReleaseSpec in places.
        XdcReleaseSpec spec = new()
        {
            IsEip1559Enabled = eip1559Enabled,
            BlockSignerContract = TestItem.AddressB,
            RandomizeSMCBinary = randomizeContract,
            BlackListedAddresses = [],
            V2Configs =
            [
                new()
            ],
        };
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        Transaction tx = Build.A.Transaction
            .WithSenderAddress(TestItem.AddressA)
            .WithTo(toRandomizeContract ? randomizeContract : TestItem.AddressD)
            .WithGasPrice((UInt256)gasPrice)
            .WithGasLimit(gasLimit)
            .WithValue(0)
            .WithType(TxType.Legacy)
            .TestObject;

        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithNumber(1)
            .WithBaseFee(eip1559Enabled ? (UInt256)XdcBaseFeeCalculator.BaseFee : UInt256.Zero)
            .TestObject;

        _transactionProcessor!.SetBlockExecutionContext(header);

        UInt256 balanceBefore = _stateProvider!.GetBalance(TestItem.AddressA);
        CallOutputTracer tracer = new();

        TransactionResult result = _transactionProcessor.Execute(tx, tracer);

        UInt256 charged = balanceBefore - _stateProvider.GetBalance(TestItem.AddressA);

        using (Assert.EnterMultipleScope())
        {
            if (expectedToBeCharged)
            {
                Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
                // Execute refunds the unused gas, so the sender pays for what it spent, at its own price.
                // Spent gas is asserted separately so the charge cannot pass vacuously on a zeroed price.
                Assert.That(tracer.GasSpent, Is.GreaterThan(0UL));
                Assert.That(charged, Is.EqualTo((UInt256)gasPrice * tracer.GasSpent));
            }
            else
            {
                Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MaxFeePerGasBelowBaseFee));
                Assert.That(charged, Is.EqualTo(UInt256.Zero));
            }
        }
    }

    [Test]
    // The floor waiver is type-agnostic, so it is worth seeing a typed transaction priced under the base fee
    // charged rather than rejected, not only the legacy ones.
    [TestCase(2 * XdcBaseFeeCalculator.BaseFee, XdcBaseFeeCalculator.BaseFee / 5, 6 * XdcBaseFeeCalculator.BaseFee / 5,
        TestName = "Fee cap above the base fee is capped at tip plus base fee")]
    [TestCase(XdcBaseFeeCalculator.BaseFee / 2, 1_000_000_000L, XdcBaseFeeCalculator.BaseFee / 2,
        TestName = "Fee cap below the base fee is exempt from the floor and charged at the cap")]
    public void BuyGas_RandomizeEip1559Transaction_ChargesEffectiveGasPrice(
        long maxFeePerGas, long maxPriorityFeePerGas, long expectedEffectiveGasPrice)
    {
        const long gasLimit = 100000;
        Address randomizeContract = TestItem.AddressC;

        XdcReleaseSpec spec = new()
        {
            IsEip1559Enabled = true,
            BlockSignerContract = TestItem.AddressB,
            RandomizeSMCBinary = randomizeContract,
            BlackListedAddresses = [],
        };
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);

        Transaction tx = Build.A.Transaction
            .WithSenderAddress(TestItem.AddressA)
            .WithTo(randomizeContract)
            .WithType(TxType.EIP1559)
            .WithMaxFeePerGas((UInt256)maxFeePerGas)
            .WithMaxPriorityFeePerGas((UInt256)maxPriorityFeePerGas)
            .WithGasLimit(gasLimit)
            .TestObject;

        XdcBlockHeader header = Build.A.XdcBlockHeader()
            .WithNumber(1)
            .WithBaseFee((UInt256)XdcBaseFeeCalculator.BaseFee)                   // 12.5 gwei
            .TestObject;

        _transactionProcessor!.SetBlockExecutionContext(header);

        UInt256 balanceBefore = _stateProvider!.GetBalance(TestItem.AddressA);
        TransactionResult result = _transactionProcessor.TestBuyGas(tx, spec, out UInt256 effectiveGasPrice);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(effectiveGasPrice, Is.EqualTo((UInt256)expectedEffectiveGasPrice));
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(balanceBefore - _stateProvider.GetBalance(TestItem.AddressA),
                Is.EqualTo(effectiveGasPrice * gasLimit));
        }
    }

    [Test]
    public void Execute_TransactionChangingCoinbaseOwner_PaysThePreviousOwner()
    {
        Address beneficiary = TestItem.AddressB;
        Address previousOwner = TestItem.AddressC;
        Address newOwner = TestItem.AddressD;
        Address ownerStore = TestItem.AddressE;
        XdcReleaseSpec spec = UseRealSpec(new XdcReleaseSpec { IsTipTrc21FeeEnabled = true });

        // The store stands in for the validator contract: the transaction overwrites the owner it holds.
        byte[] code = Prepare.EvmCode.PushData(newOwner).PushData(0).Op(Instruction.SSTORE).Done;
        _stateProvider!.CreateAccount(ownerStore, UInt256.Zero);
        _stateProvider.InsertCode(ownerStore, Keccak.Compute(code), code, spec);
        _stateProvider.Set(new StorageCell(ownerStore, UInt256.Zero), ToWord(previousOwner));
        _stateProvider.Commit(spec);
        _masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), beneficiary).Returns(ci =>
        {
            ci.Arg<IWorldState>().Get(new StorageCell(ownerStore, UInt256.Zero), out UInt256 word);
            return new Address(word.ToBigEndian()[12..]);
        });

        Transaction tx = Build.A.Transaction
            .WithTo(ownerStore)
            .WithGasPrice(1)
            .WithGasLimit(100_000)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;
        XdcBlockHeader header = (XdcBlockHeader)Build.A.XdcBlockHeader().WithNumber(1).WithGasLimit(30_000_000).TestObject;
        header.Beneficiary = beneficiary;
        _transactionProcessor!.SetBlockExecutionContext(header);

        TransactionResult result = _transactionProcessor.Execute(tx, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(TransactionResult.Ok));
            Assert.That(_stateProvider.GetBalance(previousOwner), Is.GreaterThan(UInt256.Zero));
            Assert.That(_stateProvider.GetBalance(newOwner), Is.EqualTo(UInt256.Zero));
        }
    }

    [TestCase(ExecutionOptions.Commit, false)]
    [TestCase(ExecutionOptions.SkipValidation | ExecutionOptions.BuildUp, true)]
    public void Execute_SignTransactionWithStaleNonce_IsRejectedOnlyWhenValidating(ExecutionOptions opts, bool accepted)
    {
        UseRealSpec(new XdcReleaseSpec { BlockSignerContract = TestItem.AddressF });
        _stateProvider!.IncrementNonce(TestItem.AddressA);

        TransactionResult result = ExecuteSignTransaction(nonce: 0, NullTxTracer.Instance, opts);

        Assert.That(result, Is.EqualTo(accepted ? TransactionResult.Ok : TransactionResult.TransactionNonceTooLow));
    }

    [Test]
    public void Execute_SignTransaction_ReportsACallFrameThatSpendsNoGas()
    {
        UseRealSpec(new XdcReleaseSpec { BlockSignerContract = TestItem.AddressF });
        ITxTracer tracer = Substitute.For<ITxTracer>();
        tracer.IsTracingActions.Returns(true);

        Assert.That(ExecuteSignTransaction(nonce: 0, tracer, ExecutionOptions.Commit), Is.EqualTo(TransactionResult.Ok));

        tracer.Received(1).ReportAction(200_000, UInt256.Zero, TestItem.AddressA, TestItem.AddressF, Arg.Any<ReadOnlyMemory<byte>>(), ExecutionType.TRANSACTION);
        tracer.Received(1).ReportActionEnd(200_000, Arg.Any<ReadOnlyMemory<byte>>());
    }

    private XdcReleaseSpec UseRealSpec(XdcReleaseSpec spec)
    {
        spec.V2Configs = [new V2ConfigParams()];
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        return spec;
    }

    private TransactionResult ExecuteSignTransaction(ulong nonce, ITxTracer tracer, ExecutionOptions opts)
    {
        Transaction tx = Build.A.Transaction
            .WithTo(TestItem.AddressF)
            .WithValue(0)
            .WithGasPrice(0)
            .WithGasLimit(200_000)
            .WithNonce(nonce)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;
        _transactionProcessor!.SetBlockExecutionContext(Build.A.XdcBlockHeader().WithNumber(1).WithGasLimit(30_000_000).TestObject);
        return _transactionProcessor.Process(tx, tracer, opts);
    }

    private static UInt256 ToWord(Address address) => new(address.Bytes.PadLeft(32), isBigEndian: true);

    private class TestXdcTransactionProcessor(
        ITransactionProcessor.IBlobBaseFeeCalculator blobBaseFeeCalculator,
        ISpecProvider? specProvider,
        IWorldState? worldState,
        IVirtualMachine? virtualMachine,
        ICodeInfoRepository? codeInfoRepository,
        ILogManager? logManager,
        IMasternodeVotingContract masternodeVotingContract) : XdcTransactionProcessor(blobBaseFeeCalculator, specProvider, worldState, virtualMachine, codeInfoRepository, logManager, masternodeVotingContract)
    {
        // Prices and buys gas the way Execute does, so an override of either step is exercised.
        public TransactionResult TestBuyGas(Transaction tx, IReleaseSpec spec, out UInt256 effectiveGasPrice)
        {
            effectiveGasPrice = CalculateEffectiveGasPrice(
                tx, spec.IsEip1559Enabled, VirtualMachine.BlockExecutionContext.Header.BaseFeePerGas, out _);
            return BuyGas(tx, spec, NullTxTracer.Instance, ExecutionOptions.None, in effectiveGasPrice, out _, out _, out _);
        }

        public void TestPayFees(
            Transaction tx,
            XdcBlockHeader header,
            IReleaseSpec spec,
            ITxTracer tracer,
            in TransactionSubstate substate,
            ulong spentGas,
            in UInt256 premiumPerGas,
            in UInt256 effectiveGasPrice,
            in UInt256 blobBaseFee,
            int statusCode)
        {
            ReadCoinbaseOwner(header, (IXdcReleaseSpec)spec);
            PayFees(tx, header, spec, tracer, substate, spentGas, premiumPerGas, in effectiveGasPrice, blobBaseFee, statusCode);
        }
    }
}

