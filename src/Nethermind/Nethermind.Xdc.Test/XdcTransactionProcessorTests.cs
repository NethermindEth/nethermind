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
    private IXdcReleaseSpec _spec = null!;
    private ISpecProvider _specProvider = null!;
    private IWorldState? _stateProvider;
    private IDisposable _worldStateCloser = null!;
    private IMasternodeVotingContract _masternodeVotingContract = null!;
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

    [Test]
    public void Restored_call_skips_the_owner_lookup_when_fees_are_unobserved()
    {
        XdcReleaseSpec spec = new()
        {
            IsTipTrc21FeeEnabled = true,
            BlockSignerContract = TestItem.AddressB,
            RandomizeSMCBinary = TestItem.AddressC,
            BlackListedAddresses = [],
            V2Configs = [new()]
        };
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        XdcBlockHeader header = Build.A.XdcBlockHeader().WithNumber(1).WithBaseFee(0).TestObject;
        header.Beneficiary = TestItem.AddressB;
        _transactionProcessor!.SetBlockExecutionContext(header);
        Transaction tx = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithTo(TestItem.AddressA)
            .WithNonce(0).WithGasPrice(10).WithGasLimit(100000).WithValue(0).TestObject;

        TransactionResult result = _transactionProcessor.CallAndRestore(tx, NullTxTracer.Instance);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        _masternodeVotingContract.DidNotReceive().GetCandidateOwner(Arg.Any<IWorldState>(), Arg.Any<Address>());
    }

    [Test]
    public void Execute_CoinbaseOwnerDestroyedByTheTransaction_IsPaidOnlyWhenTheTransactionFails([Values] bool reverted)
    {
        Address beneficiary = TestItem.AddressB;
        Address owner = TestItem.AddressD;
        Address caller = TestItem.AddressE;
        XdcReleaseSpec spec = UseRealSpec(new XdcReleaseSpec { IsTipTrc21FeeEnabled = true, IsEip140Enabled = true });

        // The owner destroys itself; the caller calls it and then reverts, which fails the transaction and undoes
        // the self-destruct.
        byte[] ownerCode = Prepare.EvmCode.PushData(TestItem.AddressF).Op(Instruction.SELFDESTRUCT).Done;
        byte[] callerCode = Prepare.EvmCode.Call(owner, 50_000).Revert(0, 0).Done;
        _stateProvider!.CreateAccount(owner, UInt256.Zero);
        _stateProvider.InsertCode(owner, Keccak.Compute(ownerCode), ownerCode, spec);
        _stateProvider.CreateAccount(caller, UInt256.Zero);
        _stateProvider.InsertCode(caller, Keccak.Compute(callerCode), callerCode, spec);
        _stateProvider.Commit(spec);
        _masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), beneficiary).Returns(owner);

        Transaction tx = Build.A.Transaction
            .WithTo(reverted ? caller : owner)
            .WithGasPrice(1)
            .WithGasLimit(100_000)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;
        XdcBlockHeader header = (XdcBlockHeader)Build.A.XdcBlockHeader().WithNumber(1).WithGasLimit(30_000_000).TestObject;
        header.Beneficiary = beneficiary;
        _transactionProcessor!.SetBlockExecutionContext(header);
        UInt256 senderBalance = _stateProvider.GetBalance(TestItem.AddressA);
        // Action tracing reports the self-destruct, which shows the owner ran and destroyed itself in both cases.
        ITxTracer tracer = Substitute.For<ITxTracer>();
        tracer.IsTracingActions.Returns(true);

        TransactionResult result = _transactionProcessor.Execute(tx, tracer);

        UInt256 fee = senderBalance - _stateProvider.GetBalance(TestItem.AddressA);
        tracer.Received(1).ReportSelfDestruct(owner, Arg.Any<UInt256>(), TestItem.AddressF);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(fee, Is.GreaterThan(UInt256.Zero));
            Assert.That(_stateProvider.GetBalance(owner), Is.EqualTo(reverted ? fee : UInt256.Zero));
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Execute_IsTipTrc21FeeEnabled_ShouldPayFeesToTheCorrectAddress(
        bool tipTrc21FeeEnabled,
        bool isEip1559Enabled)
    {
        XdcReleaseSpec spec = UseRealSpec(new XdcReleaseSpec { IsTipTrc21FeeEnabled = tipTrc21FeeEnabled, IsEip1559Enabled = isEip1559Enabled });

        ulong spentGas = 21000;
        UInt256 premiumPerGas = 9;
        Address beneficiaryAddress = TestItem.AddressB;
        Address ownerAddress = TestItem.AddressD;

        _stateProvider!.CreateAccount(beneficiaryAddress, AccountBalance);
        _stateProvider.CreateAccount(ownerAddress, UInt256.Zero);
        _stateProvider.Commit(spec);

        _masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), beneficiaryAddress)
            .Returns(ownerAddress);

        Transaction tx = Build.A.Transaction
            .WithTo(TestItem.AddressE)
            .WithMaxFeePerGas(10)
            .WithMaxPriorityFeePerGas(9)
            .WithGasLimit(spentGas)
            .WithType(isEip1559Enabled ? TxType.EIP1559 : TxType.Legacy)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;

        XdcBlockHeader header = (XdcBlockHeader)Build.A.XdcBlockHeader()
            .WithNumber(1)
            .WithBaseFee(isEip1559Enabled ? UInt256.One : UInt256.Zero)
            .WithGasLimit(30_000_000)
            .TestObject;
        header.Beneficiary = beneficiaryAddress;

        _transactionProcessor!.SetBlockExecutionContext(header);

        UInt256 initialBeneficiaryBalance = _stateProvider.GetBalance(beneficiaryAddress);
        UInt256 initialOwnerBalance = _stateProvider.GetBalance(ownerAddress);

        TransactionResult result = _transactionProcessor.Execute(tx, NullTxTracer.Instance);

        UInt256 beneficiaryReceivedFees = _stateProvider.GetBalance(beneficiaryAddress) - initialBeneficiaryBalance;
        UInt256 ownerReceivedFees = _stateProvider.GetBalance(ownerAddress) - initialOwnerBalance;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(TransactionResult.Ok));
            if (tipTrc21FeeEnabled)
            {
                UInt256 expectedFees = tx.CalculateEffectiveGasPrice(isEip1559Enabled, header.BaseFeePerGas) * spentGas;
                Assert.That(ownerReceivedFees, Is.EqualTo(expectedFees));
                Assert.That(beneficiaryReceivedFees, Is.EqualTo(UInt256.Zero));
            }
            else
            {
                Assert.That(beneficiaryReceivedFees, Is.EqualTo(premiumPerGas * spentGas));
                Assert.That(ownerReceivedFees, Is.EqualTo(UInt256.Zero));
            }
        }
    }

    [TestCase(false, 14, 14, 0, TestName = "Before the burn the owner receives the whole fee")]
    [TestCase(true, 14, 9, 5, TestName = "With the burn the owner receives only the tip")]
    [TestCase(true, 5, 0, 5, TestName = "With the burn a zero tip leaves the owner untouched")]
    [TestCase(true, 0, 0, 0, TestName = "With the burn an unpriced simulated call pays and burns nothing")]
    [TestCase(true, 14, 0, 5, false, TestName = "With the burn and no owner the base fee is still reported as burned")]
    public void Execute_BaseFeeBurn_SplitsTheFeeBetweenOwnerAndBurn(bool burn, int gasPrice, int ownerPerGas, int burnedPerGas, bool hasOwner = true)
    {
        const int baseFee = 5;
        const ulong spentGas = 21_000;
        Address beneficiary = TestItem.AddressB;
        Address owner = TestItem.AddressD;
        // EIP-158 is off, so a zero credit would leave the owner behind as an empty account.
        UseRealSpec(new XdcReleaseSpec { IsTipTrc21FeeEnabled = true, IsTipBaseFeeBurnEnabled = burn, IsEip1559Enabled = true });
        _masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), beneficiary).Returns(hasOwner ? owner : Address.Zero);

        Transaction tx = Build.A.Transaction
            .WithTo(TestItem.AddressE)
            .WithGasPrice((UInt256)gasPrice)
            .WithGasLimit(spentGas)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;
        XdcBlockHeader header = (XdcBlockHeader)Build.A.XdcBlockHeader()
            .WithNumber(1).WithBaseFee(baseFee).WithGasLimit(30_000_000).TestObject;
        header.Beneficiary = beneficiary;
        _transactionProcessor!.SetBlockExecutionContext(header);
        ITxTracer tracer = Substitute.For<ITxTracer>();
        tracer.IsTracingFees.Returns(true);

        TransactionResult result = _transactionProcessor.Process(tx, tracer,
            gasPrice == 0 ? ExecutionOptions.SkipValidationAndCommit : ExecutionOptions.Commit);

        UInt256 ownerFee = (UInt256)ownerPerGas * spentGas;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(TransactionResult.Ok));
            Assert.That(_stateProvider!.GetBalance(owner), Is.EqualTo(ownerFee));
            Assert.That(_stateProvider.AccountExists(owner), Is.EqualTo(ownerPerGas > 0));
            Assert.That(_stateProvider.GetBalance(Address.Zero), Is.EqualTo(UInt256.Zero));
            Assert.That(_stateProvider.GetBalance(beneficiary), Is.EqualTo(UInt256.Zero));
        }
        tracer.Received(1).ReportFees(ownerFee, (UInt256)burnedPerGas * spentGas);
    }

    // A randomize transaction reaches PayFees and must pay nobody; a sign transaction is routed to
    // ExecuteSpecialTransaction long before, and is covered here only against a future routing change.
    // The transaction carries a tip - without one the premium is zero and paying the fee out looks the
    // same as burning it, which is what hid this from the mixed-client network.
    // Every combination is worth running: the guard must hold whatever the spec, the fee regime and the
    // transaction type say, including a 1559 transaction on a pre-1559 spec that the validator would
    // reject upstream.
    [Test]
    public void Execute_SignOrRandomizeTransaction_PaysNobody(
        [Values] bool eip1559Enabled,
        [Values] bool eip1559Tx,
        [Values] bool tipTrc21FeeEnabled,
        [Values] bool toBlockSigner)
    {
        Address blockSigner = TestItem.AddressE;
        Address randomize = TestItem.AddressC;
        Address beneficiary = TestItem.AddressB;
        Address owner = TestItem.AddressD;

        XdcReleaseSpec spec = UseRealSpec(new XdcReleaseSpec
        {
            IsTipTrc21FeeEnabled = tipTrc21FeeEnabled,
            IsEip1559Enabled = eip1559Enabled,
            RandomizeSMCBinary = randomize,
            BlockSignerContract = blockSigner,
        });

        _stateProvider!.CreateAccount(beneficiary, AccountBalance);
        _stateProvider.CreateAccount(owner, UInt256.Zero);
        _stateProvider.Commit(spec);
        _masternodeVotingContract.GetCandidateOwner(Arg.Any<IWorldState>(), beneficiary).Returns(owner);

        UInt256 gasPrice = 2 * (UInt256)XdcBaseFeeCalculator.BaseFee;
        UInt256 baseFee = eip1559Enabled ? (UInt256)XdcBaseFeeCalculator.BaseFee : UInt256.Zero;

        Transaction tx = Build.A.Transaction
            .WithTo(toBlockSigner ? blockSigner : randomize)
            .WithMaxFeePerGas(gasPrice)
            // The priority fee shares its field with a legacy transaction's gas price.
            .WithMaxPriorityFeePerGas(eip1559Tx ? (UInt256)XdcBaseFeeCalculator.BaseFee : gasPrice)
            .WithGasLimit(100000)
            .WithType(eip1559Tx ? TxType.EIP1559 : TxType.Legacy)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;

        XdcBlockHeader header = (XdcBlockHeader)Build.A.XdcBlockHeader()
            .WithNumber(1)
            .WithBaseFee(baseFee)
            .WithGasLimit(30_000_000)
            .TestObject;
        header.Beneficiary = beneficiary;

        _transactionProcessor!.SetBlockExecutionContext(header);

        UInt256 beneficiaryBefore = _stateProvider.GetBalance(beneficiary);
        UInt256 ownerBefore = _stateProvider.GetBalance(owner);

        TransactionResult result = _transactionProcessor.Execute(tx, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(TransactionResult.Ok));
            Assert.That(_stateProvider.GetBalance(beneficiary), Is.EqualTo(beneficiaryBefore), "block beneficiary was paid");
            Assert.That(_stateProvider.GetBalance(owner), Is.EqualTo(ownerBefore), "candidate owner was paid");
        }
        _masternodeVotingContract.DidNotReceive().GetCandidateOwner(Arg.Any<IWorldState>(), Arg.Any<Address>());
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
    public void Execute_TransactionChangingCoinbaseOwner_PaysThePreviousOwnerThenTheNewOne()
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

        UInt256 previousOwnerBalance = _stateProvider.GetBalance(previousOwner);
        Transaction nextTx = Build.A.Transaction
            .WithTo(TestItem.AddressF)
            .WithGasPrice(1)
            .WithGasLimit(21_000)
            .WithNonce(1)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;

        TransactionResult nextResult = _transactionProcessor.Execute(nextTx, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nextResult, Is.EqualTo(TransactionResult.Ok));
            Assert.That(_stateProvider.GetBalance(newOwner), Is.GreaterThan(UInt256.Zero));
            Assert.That(_stateProvider.GetBalance(previousOwner), Is.EqualTo(previousOwnerBalance));
        }
    }

    [TestCase(ExecutionOptions.Commit, false)]
    [TestCase(ExecutionOptions.CommitAndRestore, true)]
    [TestCase(ExecutionOptions.SkipValidationAndCommit, true)]
    public void Execute_SignTransactionWithStaleNonce_IsRejectedOnlyWhenValidating(ExecutionOptions opts, bool accepted)
    {
        UseRealSpec(new XdcReleaseSpec { BlockSignerContract = TestItem.AddressF });
        _stateProvider!.IncrementNonce(TestItem.AddressA);

        TransactionResult result = ExecuteSignTransaction(nonce: 0, NullTxTracer.Instance, opts);

        Assert.That(result, Is.EqualTo(accepted ? TransactionResult.Ok : TransactionResult.TransactionNonceTooLow));
    }

    [TestCase(ExecutionOptions.Commit, 1UL)]
    [TestCase(ExecutionOptions.SkipValidationAndCommit, 1UL)]
    [TestCase(ExecutionOptions.SkipValidationAndCommit | ExecutionOptions.SkipRollupFees, 0UL)]
    public void Execute_SignTransaction_IncrementsTheNonceUnlessSimulatedFromCallArguments(ExecutionOptions opts, ulong expectedNonce)
    {
        UseRealSpec(new XdcReleaseSpec { BlockSignerContract = TestItem.AddressF });

        TransactionResult result = ExecuteSignTransaction(nonce: 0, NullTxTracer.Instance, opts);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(TransactionResult.Ok));
            Assert.That(_stateProvider!.GetNonce(TestItem.AddressA), Is.EqualTo(expectedNonce));
        }
    }

    [TestCase(0UL)]
    [TestCase(1UL)]
    public void Estimate_SignTransaction_ReturnsZeroGas(ulong accountNonce)
    {
        XdcReleaseSpec spec = UseRealSpec(new XdcReleaseSpec { BlockSignerContract = TestItem.AddressF });
        for (ulong i = 0; i < accountNonce; i++)
            _stateProvider!.IncrementNonce(TestItem.AddressA);
        Transaction tx = BuildSignTransaction(nonce: 0);
        XdcBlockHeader header = (XdcBlockHeader)Build.A.XdcBlockHeader().WithNumber(1).WithGasLimit(30_000_000).TestObject;

        // The sign route charges no gas, and the pool admits a sign transaction whatever its gas limit, as XDPoSChain's does.
        GasEstimation estimate = new GasEstimator(_transactionProcessor!, _stateProvider!).Estimate(tx, new BlockExecutionContext(header, spec), errorMargin: 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(estimate.Error, Is.Null);
            Assert.That(estimate.Gas, Is.EqualTo(0UL));
        }
    }

    [Test]
    public void Execute_SignTransaction_ReportsItsLogInACallFrameThatSpendsNoGas([Values] bool tracingActions)
    {
        UseRealSpec(new XdcReleaseSpec { BlockSignerContract = TestItem.AddressF });
        ITxTracer tracer = Substitute.For<ITxTracer>();
        tracer.IsTracingActions.Returns(tracingActions);
        tracer.IsTracingLogs.Returns(true);

        Assert.That(ExecuteSignTransaction(nonce: 0, tracer, ExecutionOptions.Commit), Is.EqualTo(TransactionResult.Ok));

        if (tracingActions)
        {
            Received.InOrder(() =>
            {
                tracer.ReportAction(200_000, UInt256.Zero, TestItem.AddressA, TestItem.AddressF, Arg.Any<ReadOnlyMemory<byte>>(), ExecutionType.TRANSACTION);
                tracer.ReportLog(Arg.Is<LogEntry>(log => log.Address == TestItem.AddressF));
                tracer.ReportActionEnd(200_000, Arg.Any<ReadOnlyMemory<byte>>());
            });
        }
        else
        {
            tracer.Received(1).ReportLog(Arg.Is<LogEntry>(log => log.Address == TestItem.AddressF));
            tracer.DidNotReceive().ReportAction(
                Arg.Any<ulong>(), Arg.Any<UInt256>(), Arg.Any<Address>(), Arg.Any<Address>(), Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<ExecutionType>(), Arg.Any<bool>());
            tracer.DidNotReceive().ReportActionEnd(Arg.Any<ulong>(), Arg.Any<ReadOnlyMemory<byte>>());
        }
    }

    [Test]
    public void Execute_ContractCreationWithBlackListingEnabled_IsExecuted()
    {
        UseRealSpec(new XdcReleaseSpec { IsBlackListingEnabled = true, BlackListedAddresses = [TestItem.AddressB] });
        _transactionProcessor!.SetBlockExecutionContext(Build.A.XdcBlockHeader().WithNumber(1).WithGasLimit(30_000_000).TestObject);
        Transaction creation = Build.A.Transaction
            .WithCode([0])
            .WithValue(0)
            .WithGasPrice(0)
            .WithGasLimit(200_000)
            .WithNonce(0)
            .WithSenderAddress(TestItem.AddressA)
            .TestObject;

        TransactionResult result = _transactionProcessor.Execute(creation, NullTxTracer.Instance);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
    }

    private XdcReleaseSpec UseRealSpec(XdcReleaseSpec spec)
    {
        spec.V2Configs = [new V2ConfigParams()];
        _specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        return spec;
    }

    private TransactionResult ExecuteSignTransaction(ulong nonce, ITxTracer tracer, ExecutionOptions opts)
    {
        _transactionProcessor!.SetBlockExecutionContext(Build.A.XdcBlockHeader().WithNumber(1).WithGasLimit(30_000_000).TestObject);
        return _transactionProcessor.Process(BuildSignTransaction(nonce), tracer, opts);
    }

    private static Transaction BuildSignTransaction(ulong nonce) => Build.A.Transaction
        .WithTo(TestItem.AddressF)
        .WithValue(0)
        .WithGasPrice(0)
        .WithGasLimit(200_000)
        .WithNonce(nonce)
        .WithSenderAddress(TestItem.AddressA)
        .TestObject;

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
    }
}

