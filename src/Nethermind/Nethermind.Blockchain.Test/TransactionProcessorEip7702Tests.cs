// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.Evm.State;
using NUnit.Framework;
using System.Collections.Generic;
using Nethermind.Core.Crypto;
using System;
using System.Linq;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core.Test;
using Nethermind.Int256;

namespace Nethermind.Evm.Test;

[TestFixture]
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
internal class TransactionProcessorEip7702Tests
{
    private ISpecProvider _specProvider;
    private IEthereumEcdsa _ethereumEcdsa;
    private ITransactionProcessor _transactionProcessor;
    private IWorldState _stateProvider;
    private IDisposable _worldStateCloser;

    [SetUp]
    public void Setup() => Initialize(Prague.Instance);

    private void UseSpec(IReleaseSpec spec)
    {
        _worldStateCloser.Dispose();
        Initialize(spec);
    }

    private void Initialize(IReleaseSpec spec, Address? rejectedAuthority = null)
    {
        _specProvider = new TestSpecProvider(spec);
        _stateProvider = TestWorldStateFactory.CreateForTest();
        _worldStateCloser = _stateProvider.BeginScope(IWorldState.PreGenesis);
        EthereumCodeInfoRepository codeInfoRepository = new(_stateProvider);
        EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        _transactionProcessor = rejectedAuthority is null
            ? new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, _specProvider, _stateProvider, virtualMachine, codeInfoRepository, LimboLogs.Instance)
            : new AuthorizationPolicyTransactionProcessor(BlobBaseFeeCalculator.Instance, _specProvider, _stateProvider, virtualMachine, codeInfoRepository, LimboLogs.Instance, rejectedAuthority);
        _ethereumEcdsa = new EthereumEcdsa(_specProvider.ChainId);
    }

    [TearDown]
    public void TearDown() => _worldStateCloser.Dispose();

    public enum AuthorityPreState
    {
        Nonexistent,
        ExistingLeaf,
        ExistingDelegation
    }

    public static IEnumerable<TestCaseData> Eip8037AuthChargeCases()
    {
        yield return new TestCaseData(AuthorityPreState.Nonexistent, new[] { false }, 0UL, GasCostOf.NewAccountState + GasCostOf.PerAuthBaseState)
            .SetName("Nonexistent authority set - charges new account and auth-base state gas");
        yield return new TestCaseData(AuthorityPreState.Nonexistent, new[] { true }, 0UL, GasCostOf.NewAccountState)
            .SetName("Nonexistent authority clear - charges new account state gas");
        yield return new TestCaseData(AuthorityPreState.ExistingLeaf, new[] { false }, 0UL, GasCostOf.PerAuthBaseState)
            .SetName("Existing authority leaf set - charges auth-base state gas");
        yield return new TestCaseData(AuthorityPreState.ExistingLeaf, new[] { true }, 0UL, 0L)
            .SetName("Existing authority leaf clear - charges no state gas");
        yield return new TestCaseData(AuthorityPreState.ExistingDelegation, new[] { false }, 1UL, 0L)
            .SetName("Existing delegation overwrite - charges no state gas");
        yield return new TestCaseData(AuthorityPreState.ExistingDelegation, new[] { true }, 1UL, 0L)
            .SetName("Existing delegation clear - charges no state gas");
        yield return new TestCaseData(AuthorityPreState.ExistingLeaf, new[] { true, false }, 0UL, GasCostOf.PerAuthBaseState)
            .SetName("Existing authority leaf clear then set - charges auth-base state gas");
        yield return new TestCaseData(AuthorityPreState.ExistingDelegation, new[] { true, false }, 1UL, 0L)
            .SetName("Existing delegation clear then set - charges no state gas");
        yield return new TestCaseData(AuthorityPreState.ExistingLeaf, new[] { false, true, false }, 0UL, GasCostOf.PerAuthBaseState)
            .SetName("Existing authority leaf set, clear, set - charges auth-base state gas once");
        yield return new TestCaseData(AuthorityPreState.ExistingDelegation, new[] { false, true, false }, 1UL, 0L)
            .SetName("Existing delegation set, clear, set - charges no state gas");
    }

    [TestCaseSource(nameof(Eip8037AuthChargeCases))]
    public void Execute_Eip8037AuthCharges_UpdateReceiptAndBlockGas(
        AuthorityPreState authorityPreState,
        bool[] clearDelegations,
        ulong authorityNonce,
        long expectedTopFrameStateGas)
    {
        UseSpec(Amsterdam.Instance);

        PrivateKey authority = TestItem.PrivateKeyA;
        PrivateKey sender = TestItem.PrivateKeyB;
        Address previousDelegation = TestItem.AddressC;
        Address newDelegation = TestItem.AddressD;

        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        DeployCode(previousDelegation, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployCode(newDelegation, Prepare.EvmCode.Op(Instruction.STOP).Done);

        if (authorityPreState is not AuthorityPreState.Nonexistent)
        {
            UInt256 authorityBalance = authorityPreState is AuthorityPreState.ExistingLeaf ? UInt256.One : UInt256.Zero;
            _stateProvider.CreateAccount(authority.Address, authorityBalance, authorityNonce);
        }

        if (authorityPreState is AuthorityPreState.ExistingDelegation)
        {
            byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. previousDelegation.Bytes];
            _stateProvider.InsertCode(authority.Address, ValueKeccak.Compute(delegation), delegation, Amsterdam.Instance);
        }

        ulong reservoir = GasCostOf.NewAccountState + GasCostOf.PerAuthBaseState;
        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(newDelegation)
            .WithGasLimit(Eip7825Constants.DefaultTxGasLimitCap + reservoir)
            .WithAuthorizationCode(clearDelegations
                .Select((clear, i) => _ethereumEcdsa.Sign(authority, _specProvider.ChainId, clear ? Address.Zero : newDelegation, authorityNonce + (ulong)i))
                .ToArray())
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(ulong.MaxValue)
            .WithTimestamp(MainnetSpecProvider.AmsterdamBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(Eip7825Constants.DefaultTxGasLimitCap + reservoir)
            .TestObject;

        BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.StartNewBlockTrace(block);
        using ITxTracer txTracer = receiptsTracer.StartNewTxTrace(tx);
        TransactionResult result = _transactionProcessor.Execute(
            tx,
            new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)),
            receiptsTracer);
        receiptsTracer.EndTxTrace();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(result.EvmExceptionType, Is.EqualTo(EvmExceptionType.None));
        }
        // Intrinsic execution = TX base + value-bearing recipient touch + EIP-7702 per-auth execution.
        // Applying a valid authorization writes the authority leaf once; state charges are direct
        // top-frame charges and are not refunded.
        ulong intrinsicExecutionGas = GasCostOf.TransactionEip2780 + Eip8038Constants.ColdAccountAccess
            + GasCostOf.TxValueCostEip2780 + Eip8038Constants.PerAuthBaseExecution * (ulong)clearDelegations.Length;
        ulong topFrameExecutionGas = Eip8038Constants.AccountWrite;
        ulong topFrameStateGas = (ulong)expectedTopFrameStateGas;
        ulong expectedSpentGas = intrinsicExecutionGas + topFrameExecutionGas + topFrameStateGas;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.SpentGas, Is.EqualTo(expectedSpentGas));
            Assert.That(receiptsTracer.LastReceipt.GasUsedTotal, Is.EqualTo(expectedSpentGas));
            Assert.That(block.Header.GasUsed, Is.EqualTo(Math.Max(intrinsicExecutionGas + topFrameExecutionGas, topFrameStateGas)));
            Assert.That(_stateProvider.GetNonce(authority.Address), Is.EqualTo(authorityNonce + (ulong)clearDelegations.Length));
        }

        byte[] expectedCode = clearDelegations[^1]
            ? []
            : [.. Eip7702Constants.DelegationHeader, .. newDelegation.Bytes];
        Assert.That(_stateProvider.GetCode(authority.Address), Is.SequenceEqualTo(expectedCode));
    }

    [Test]
    public void Execute_TxHasAuthorizationWithCodeThatSavesCallerAddress_ExpectedAddressIsSaved()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        //Save caller in storage slot 0
        byte[] code = Prepare.EvmCode
            .Op(Instruction.CALLER)
            .Op(Instruction.PUSH0)
            .Op(Instruction.SSTORE)
            .Done;
        DeployCode(codeSource, code);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(signer, _specProvider.ChainId, codeSource, 0))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        _stateProvider.Get(new StorageCell(signer.Address, 0), out UInt256 storageValue1);
        ReadOnlySpan<byte> cell = storageValue1.ToMinimalBigEndian();

        Assert.That(new Address(cell), Is.EqualTo(sender.Address));
    }

    public static IEnumerable<TestCaseData> DelegatedAndNotDelegatedCodeCases()
    {
        byte[] delegatedCode = new byte[23];
        Eip7702Constants.DelegationHeader.CopyTo(delegatedCode);
        yield return new TestCaseData(delegatedCode, true).SetName("Delegated code - should insert");
        yield return new TestCaseData(Prepare.EvmCode.Op(Instruction.GAS).Done, false).SetName("Non-delegated code - should not insert");
    }
    [TestCaseSource(nameof(DelegatedAndNotDelegatedCodeCases))]
    public void Execute_TxHasAuthorizationCodeButAuthorityHasCode_OnlyInsertIfExistingCodeIsDelegated(byte[] authorityCode, bool shouldInsert)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        //Save caller in storage slot 0
        byte[] code = Prepare.EvmCode
            .Op(Instruction.CALLER)
            .Op(Instruction.PUSH0)
            .Op(Instruction.SSTORE)
            .Done;
        DeployCode(codeSource, code);
        DeployCode(signer.Address, authorityCode);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(60_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(signer, _specProvider.ChainId, codeSource, 0))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        ReadOnlySpan<byte> signerCode = _stateProvider.GetCodeSpan(signer.Address);

        byte[] expectedCode = shouldInsert ? [.. Eip7702Constants.DelegationHeader, .. codeSource.Bytes] : authorityCode;

        Assert.That(signerCode, Is.SequenceEqualTo(expectedCode));
    }

    public static IEnumerable<TestCaseData> SenderSignerCases()
    {
        yield return new TestCaseData(TestItem.PrivateKeyA, TestItem.PrivateKeyB, 0ul).SetName("Different sender and signer, nonce 0");
        yield return new TestCaseData(TestItem.PrivateKeyA, TestItem.PrivateKeyA, 1ul).SetName("Same sender and signer, nonce 1");
    }
    [TestCaseSource(nameof(SenderSignerCases))]
    public void Execute_SenderAndSignerIsTheSameOrNotWithCodeThatSavesCallerAddress_SenderAddressIsSaved(PrivateKey sender, PrivateKey signer, ulong nonce)
    {
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        //Save caller in storage slot 0
        byte[] code = Prepare.EvmCode
            .Op(Instruction.CALLER)
            .Op(Instruction.PUSH0)
            .Op(Instruction.SSTORE)
            .Done;
        DeployCode(codeSource, code);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(600_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(signer, _specProvider.ChainId, codeSource, nonce))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        _stateProvider.Get(new StorageCell(signer.Address, 0), out UInt256 storageValue2);
        ReadOnlySpan<byte> cellValue = storageValue2.ToMinimalBigEndian();

        Assert.That(cellValue, Is.SequenceEqualTo(sender.Address.Bytes));
    }

    public static IEnumerable<TestCaseData> DifferentAuthorityTupleValues()
    {
        yield return new TestCaseData(1ul, 0ul, true).SetName("Base case - correct chainId and nonce, expects delegation");
        yield return new TestCaseData(1ul, 1ul, false).SetName("Wrong nonce - no delegation");
        yield return new TestCaseData(2ul, 0ul, false).SetName("Wrong chainId - no delegation");
        yield return new TestCaseData(2ul, ulong.MaxValue, false).SetName("Nonce too high - no delegation");
    }

    [TestCaseSource(nameof(DifferentAuthorityTupleValues))]
    public void Execute_AuthorityTupleHasDifferentData_EOACodeIsEmptyOrAsExpected(ulong chainId, ulong nonce, bool expectDelegation)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        //Save caller in storage slot 0
        byte[] code = Prepare.EvmCode
            .Op(Instruction.CALLER)
            .Op(Instruction.PUSH0)
            .Op(Instruction.SSTORE)
            .Done;
        DeployCode(codeSource, code);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(signer, chainId, codeSource, nonce))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        byte[]? actual = _stateProvider.GetCode(signer.Address).ToArray();
        Assert.That(Eip7702Constants.IsDelegatedCode(actual), Is.EqualTo(expectDelegation));
    }

    [TestCase(ulong.MaxValue, false)]
    [TestCase(ulong.MaxValue - 1, true)]
    public void Execute_AuthorityNonceHasMaxValueOrBelow_MaxValueNonceIsNotAllowed(ulong nonce, bool expectDelegation)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        _stateProvider.CreateAccount(signer.Address, 0, nonce);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(signer, 0, codeSource, nonce))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        byte[]? actual = _stateProvider.GetCode(signer.Address).ToArray();
        Assert.That(Eip7702Constants.IsDelegatedCode(actual), Is.EqualTo(expectDelegation));
    }

    [Test]
    public void Execute_TxHasDifferentAmountOfAuthorizedCode_UsedGasIsExpected([Values(1ul, 10ul, 99ul)] ulong count)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(GasCostOf.Transaction + GasCostOf.NewAccount * count)
            .WithAuthorizationCode(Enumerable.Range(0, (int)count)
                                             .Select(i => _ethereumEcdsa.Sign(
                                                 signer,
                                                 _specProvider.ChainId,
                                                 TestItem.AddressC,
                                                 0)).ToArray())
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(ulong.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(100000000).TestObject;

        CallOutputTracer tracer = new();

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);

        Assert.That(tracer.GasSpent, Is.EqualTo(GasCostOf.Transaction + GasCostOf.NewAccount * count));
    }

    [Test]
    public void Execute_ExistingAuthorityRefundIsReportedBeforeFirstOpcodeWhenExecutionReverts()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        _stateProvider.CreateAccount(authority.Address, 1);
        DeployCode(codeSource, Prepare.EvmCode
            .Op(Instruction.PUSH0)
            .Op(Instruction.PUSH0)
            .Op(Instruction.REVERT)
            .Done);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(codeSource)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(authority, _specProvider.ChainId, codeSource, 0))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(ulong.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10_000_000)
            .TestObject;
        InitialRefundTracer tracer = new();

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);

        Assert.That(tracer.RefundAtFirstOperation, Is.EqualTo(GasCostOf.NewAccount - GasCostOf.PerAuthBaseCost));
    }

    public void Execute_TxHasDifferentAmount()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(Enumerable.Range(0, 2)
                                             .Select(i => _ethereumEcdsa.Sign(
                                                 signer,
                                                 _specProvider.ChainId,
                                                 TestItem.AddressC,
                                                 0)).ToArray())
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(100000000).TestObject;

        CallOutputTracer tracer = new();

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);

    }

    private static IEnumerable<object> EvmExecutionErrorCases()
    {
        byte[] runOutOfGasCode = Prepare.EvmCode
          .Op(Instruction.CALLER)
          .Op(Instruction.BALANCE)
          .Op(Instruction.PUSH0)
          .Op(Instruction.JUMP)
          .Done;
        yield return new object[] { runOutOfGasCode };
        byte[] revertExecution = Prepare.EvmCode
          .Op(Instruction.REVERT)
          .Done;
        yield return new object[] { revertExecution };
    }
    [TestCaseSource(nameof(EvmExecutionErrorCases))]
    public void Execute_TxWithDelegationRunsOutOfGas_DelegationRefundIsStillApplied(byte[] executionErrorCode)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        Address codeSource = TestItem.AddressB;

        _stateProvider.CreateAccount(codeSource, 0);
        _stateProvider.InsertCode(codeSource, executionErrorCode, Prague.Instance);
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        const long gasLimit = 10_000_000;
        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(codeSource)
            .WithGasLimit(gasLimit)
            .WithAuthorizationCode(
            _ethereumEcdsa.Sign(
                sender,
                _specProvider.ChainId,
                Address.Zero,
                1)
            )
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(long.MaxValue).TestObject;

        CallOutputTracer tracer = new();

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);

        Assert.That(tracer.GasSpent, Is.EqualTo(gasLimit - GasCostOf.NewAccount + GasCostOf.PerAuthBaseCost));
    }

    [Test]
    public void Execute_TxAuthorizationListWithBALANCE_WarmAccountReadGasIsCharged()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        byte[] code = Prepare.EvmCode
            .PushData(signer.Address)
            .Op(Instruction.BALANCE)
            .Done;
        DeployCode(codeSource, code);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(60_000)
            .WithAuthorizationCode(
                _ethereumEcdsa.Sign(
                    signer,
                    _specProvider.ChainId,
                    codeSource,
                    0))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(100000000).TestObject;

        CallOutputTracer tracer = new();

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);
        //Tx should only be charged for warm state read
        Assert.That(tracer.GasSpent, Is.EqualTo(GasCostOf.Transaction
            + GasCostOf.NewAccount
            + Prague.Instance.GasCosts.BalanceCost
            + GasCostOf.WarmStateRead
            + GasCostOf.VeryLow));
    }

    [Test]
    public void Execute_AuthorizationPolicyRejectionKeepsAuthorityColdAndAllowsLaterTuple([Values] bool rejectFirst)
    {
        Address rejectedAuthority = TestItem.AddressA;
        Address allowedAuthority = TestItem.AddressB;
        Address codeSource = TestItem.AddressC;
        PrivateKey sender = TestItem.PrivateKeyD;
        PrivateKey rejectedSigner = TestItem.PrivateKeyA;
        PrivateKey allowedSigner = TestItem.PrivateKeyB;

        _worldStateCloser.Dispose();
        Initialize(Prague.Instance, rejectFirst ? rejectedAuthority : null);

        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        _stateProvider.CreateAccount(rejectedAuthority, UInt256.One, 1);
        _stateProvider.CreateAccount(allowedAuthority, UInt256.One, 1);
        DeployCode(codeSource, Prepare.EvmCode
            .PushData(rejectedAuthority)
            .Op(Instruction.BALANCE)
            .Done);

        AuthorizationTuple[] authorizationList =
        [
            _ethereumEcdsa.Sign(rejectedSigner, _specProvider.ChainId, codeSource, 1),
            _ethereumEcdsa.Sign(allowedSigner, _specProvider.ChainId, codeSource, 1),
        ];
        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(allowedAuthority)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(authorizationList)
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10_000_000)
            .TestObject;

        RefundAndGasTracer tracer = new();
        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);

        ulong preRefundGas = GasCostOf.Transaction
            + 2 * GasCostOf.NewAccount
            + GasCostOf.VeryLow
            + Prague.Instance.GasCosts.BalanceCost
            + (rejectFirst ? GasCostOf.ColdAccountAccess : GasCostOf.WarmStateRead);
        ulong authorizationRefund = rejectFirst
            ? GasCostOf.NewAccount - GasCostOf.PerAuthBaseCost
            : 2 * (GasCostOf.NewAccount - GasCostOf.PerAuthBaseCost);
        ulong expectedGas = preRefundGas - Math.Min(preRefundGas / RefundHelper.MaxRefundQuotientEIP3529, authorizationRefund);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.GasSpent, Is.EqualTo(expectedGas));
            Assert.That(tracer.RefundAtFirstOperation, Is.EqualTo(rejectFirst ? GasCostOf.NewAccount - GasCostOf.PerAuthBaseCost : 2 * (GasCostOf.NewAccount - GasCostOf.PerAuthBaseCost)));
            Assert.That(_stateProvider.GetNonce(rejectedAuthority), Is.EqualTo(rejectFirst ? 1UL : 2UL));
            Assert.That(Eip7702Constants.IsDelegatedCode(_stateProvider.GetCode(rejectedAuthority).ToArray()), Is.EqualTo(!rejectFirst));
            Assert.That(Eip7702Constants.IsDelegatedCode(_stateProvider.GetCode(allowedAuthority).ToArray()), Is.True);
        }
    }

    [Test]
    public void Execute_AuthorizationListHasSameAuthorityButDifferentCode_OnlyLastInstanceIsUsed([Values(2, 1)] int expectedStoredValue)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address firstCodeSource = TestItem.AddressC;
        Address secondCodeSource = TestItem.AddressD;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        byte[] firstCode = Prepare.EvmCode
            .PushData(0)
            .Op(Instruction.PUSH0)
            .Op(Instruction.SSTORE)
            .Done;
        DeployCode(firstCodeSource, firstCode);

        byte[] secondCode = Prepare.EvmCode
            .PushData(expectedStoredValue)
            .Op(Instruction.PUSH0)
            .Op(Instruction.SSTORE)
            .Done;
        DeployCode(secondCodeSource, secondCode);

        AuthorizationTuple[] authList = [
            _ethereumEcdsa.Sign(
                    signer,
                    _specProvider.ChainId,
                    firstCodeSource,
                    0),
            _ethereumEcdsa.Sign(
                    signer,
                    _specProvider.ChainId,
                    secondCodeSource,
                    1),
        ];
        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(authList)
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;

        _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        _stateProvider.Get(new StorageCell(signer.Address, 0), out UInt256 storageValue3);
        Assert.That(storageValue3.ToMinimalBigEndian(), Is.EqualTo(new[] { expectedStoredValue }));
    }

    [TestCase]
    public void Execute_FirstTxHasAuthorizedCodeThatIncrementsAndSecondDoesNot_StorageSlotIsOnlyIncrementedOnce()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey signer = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        // Increment by 1 every time it's called
        byte[] code = Prepare.EvmCode
            .Op(Instruction.PUSH0)
            .Op(Instruction.SLOAD)
            .PushData(1)
            .Op(Instruction.ADD)
            .Op(Instruction.PUSH0)
            .Op(Instruction.SSTORE)
            .Done;
        DeployCode(codeSource, code);

        Transaction tx1 = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(
                    signer,
                    _specProvider.ChainId,
                    codeSource,
                    0))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        // tx2 clears the delegation by authorizing address(0), then calls signer — no code runs
        Transaction tx2 = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithNonce(1)
            .WithTo(signer.Address)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(signer, _specProvider.ChainId, Address.Zero, 1))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx1, tx2)
            .WithGasLimit(10000000).TestObject;

        BlockExecutionContext blkCtx = new(block.Header, _specProvider.GetSpec(block.Header));
        _transactionProcessor.Execute(tx1, blkCtx, NullTxTracer.Instance);
        _transactionProcessor.Execute(tx2, blkCtx, NullTxTracer.Instance);

        _stateProvider.Get(new StorageCell(signer.Address, 0), out UInt256 storageValue4);
        Assert.That(storageValue4.ToMinimalBigEndian(), Is.EqualTo(new[] { 1 }));
    }

    public static IEnumerable<TestCaseData> OpcodesWithEXTCODE()
    {
        //EXTCODESIZE should return 23
        yield return new TestCaseData(
            Prepare.EvmCode
            .PushData(TestItem.AddressA)
            .Op(Instruction.EXTCODESIZE)
            .Op(Instruction.PUSH0)
            .Op(Instruction.MSTORE8)
            .PushData(1)
            .Op(Instruction.PUSH0)
            .Op(Instruction.RETURN)
            .Done,
            new byte[] { (byte)Eip7702Constants.DelegationDesignatorLength }).SetName("EXTCODESIZE returns delegation designator length");
        byte[] delegationCode = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes];

        yield return new TestCaseData(
            Prepare.EvmCode
            .PushData(TestItem.AddressA)
            .Op(Instruction.EXTCODEHASH)
            .Op(Instruction.PUSH0)
            .Op(Instruction.MSTORE)
            .PushData(32)
            .Op(Instruction.PUSH0)
            .Op(Instruction.RETURN)
            .Done,
            Keccak.Compute(delegationCode).Bytes.ToArray()).SetName("EXTCODEHASH returns hash of delegation code");
        //EXTCODECOPY should copy the delegation designator
        byte[] code = Prepare.EvmCode
            .PushData(TestItem.AddressA)
            .Op(Instruction.DUP1)
            .Op(Instruction.EXTCODESIZE)
            .Op(Instruction.PUSH0)
            .Op(Instruction.PUSH0)
            .Op(Instruction.DUP4)
            .Op(Instruction.EXTCODECOPY)
            .PushData(23)
            .Op(Instruction.PUSH0)
            .Op(Instruction.RETURN)
            .Done;
        yield return new TestCaseData(
            code,
            delegationCode).SetName("EXTCODECOPY copies delegation designator");
    }
    [TestCaseSource(nameof(OpcodesWithEXTCODE))]
    public void Execute_DelegatedCodeUsesEXTOPCODES_ReturnsExpectedValue(byte[] code, byte[] expectedValue)
    {
        PrivateKey signer = TestItem.PrivateKeyA;
        PrivateKey sender = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        DeployCode(codeSource, code);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(signer.Address)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(
                    signer,
                    _specProvider.ChainId,
                    codeSource,
                    0))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;
        CallOutputTracer callOutputTracer = new();
        _ = _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), callOutputTracer);

        Assert.That(callOutputTracer.ReturnValue, Is.SequenceEqualTo(expectedValue));
    }

    public static IEnumerable<TestCaseData> EXTCODEHASHAccountSetup()
    {
        yield return new TestCaseData(static (IWorldState state, Address account) =>
            {
                //Account does not exists
            },
            new byte[] { 0x0 }
        ).SetName("Account does not exist - returns zero");
        byte[] code = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressD.Bytes];
        yield return new TestCaseData(
            static (IWorldState state, Address account) =>
            {
                //Account is delegated
                byte[] code = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressD.Bytes];
                state.CreateAccountIfNotExists(account, 0);
                state.InsertCode(account, ValueKeccak.Compute(code), code, Prague.Instance);

            },
            ValueKeccak.Compute(code).Bytes.ToArray()
        ).SetName("Account is delegated - returns delegation code hash");
        yield return new TestCaseData(static (IWorldState state, Address account) =>
            {
                //Account exists but is not delegated
                state.CreateAccountIfNotExists(account, 1);
            },
            Keccak.OfAnEmptyString.ValueHash256.ToByteArray()
        ).SetName("Account exists not delegated - returns empty string hash");
        yield return new TestCaseData(static (IWorldState state, Address account) =>
            {
                //Account is dead
                state.CreateAccountIfNotExists(account, 0);
            },
            new byte[] { 0x0 }
        ).SetName("Account is dead - returns zero");
    }

    [TestCaseSource(nameof(EXTCODEHASHAccountSetup))]
    public void Execute_CodeSavesEXTCODEHASHWhenAccountIsDelegatedOrNot_SavesExpectedValue(Action<IWorldState, Address> setupAccount, byte[] expected)
    {
        PrivateKey signer = TestItem.PrivateKeyA;
        PrivateKey sender = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;

        setupAccount(_stateProvider, signer.Address);

        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        byte[] code = Prepare.EvmCode
            .PushData(signer.Address)
            .Op(Instruction.EXTCODEHASH)
            .Op(Instruction.PUSH0)
            .Op(Instruction.SSTORE)
            .Done;

        DeployCode(codeSource, code);

        _stateProvider.Commit(Prague.Instance, true);

        Transaction tx = Build.A.Transaction
            .WithTo(codeSource)
            .WithGasLimit(100_000)
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;
        _ = _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        _stateProvider.Get(new StorageCell(codeSource, 0), out UInt256 storageValue5);
        ReadOnlySpan<byte> actual = storageValue5.ToMinimalBigEndian();
        Assert.That(actual, Is.SequenceEqualTo(expected));
    }
    public static IEnumerable<TestCaseData> AccountAccessGasCases()
    {
        byte[] extcodesizeCode =
            Prepare.EvmCode
            .PushData(TestItem.AddressA)
            .Op(Instruction.EXTCODESIZE)
            .Done;
        yield return new TestCaseData(
            extcodesizeCode,
            GasCostOf.Transaction
            + GasCostOf.ColdAccountAccess
            + GasCostOf.VeryLow,
            true,
            100_000ul,
            false
        ).SetName("EXTCODESIZE delegated - cold access");
        yield return new TestCaseData(
            extcodesizeCode,
            23602ul,
            true,
            //Gas limit is set so it doesn't have enough for accessing the account
            23602ul,
            true
        ).SetName("EXTCODESIZE delegated - out of gas");
        yield return new TestCaseData(
            extcodesizeCode,
            GasCostOf.Transaction
            + GasCostOf.ColdAccountAccess
            + GasCostOf.VeryLow,
            false,
            100_000ul,
            false
        ).SetName("EXTCODESIZE not delegated - cold access");
        byte[] extcodecopyCode =
            Prepare.EvmCode
            .Op(Instruction.PUSH0)
            .Op(Instruction.PUSH0)
            .Op(Instruction.PUSH0)
            .PushData(TestItem.AddressA)
            .Op(Instruction.EXTCODECOPY)
            .Done;
        yield return new TestCaseData(
            extcodecopyCode,
            GasCostOf.Transaction
            + GasCostOf.ColdAccountAccess
            + GasCostOf.VeryLow
            + GasCostOf.Base * 3,
            true,
            100_000ul,
            false
        ).SetName("EXTCODECOPY delegated - cold access");
        yield return new TestCaseData(
            extcodecopyCode,
            GasCostOf.Transaction
            + GasCostOf.ColdAccountAccess
            + GasCostOf.VeryLow
            + GasCostOf.Base * 3,
            false,
            100_000ul,
            false
        ).SetName("EXTCODECOPY not delegated - cold access");
        byte[] extcodehashCode =
            Prepare.EvmCode
            .PushData(TestItem.AddressA)
            .Op(Instruction.EXTCODEHASH)
            .Done;
        yield return new TestCaseData(
            extcodehashCode,
            GasCostOf.Transaction
            + GasCostOf.ColdAccountAccess
            + GasCostOf.VeryLow,
            true,
            100_000ul,
            false
        ).SetName("EXTCODEHASH delegated - cold access");
        yield return new TestCaseData(
            extcodehashCode,
            GasCostOf.Transaction
            + GasCostOf.ColdAccountAccess
            + GasCostOf.VeryLow,
            false,
            100_000ul,
            false
        ).SetName("EXTCODEHASH not delegated - cold access");
        byte[] callOpcode =
            Prepare.EvmCode
            .PushData(0)
            .PushData(0)
            .PushData(0)
            .PushData(0)
            .PushData(0)
            .PushData(TestItem.AddressA)
            .PushData(0)
            .Op(Instruction.CALL)
            .Done;
        yield return new TestCaseData(
            callOpcode,
            GasCostOf.Transaction
            + GasCostOf.WarmStateRead
            + GasCostOf.ColdAccountAccess
            + GasCostOf.VeryLow * 7,
            true,
            100_000ul,
            false
        ).SetName("CALL delegated - cold access");
        yield return new TestCaseData(
            callOpcode,
            23621ul,
            true,
            //Gas limit is set so it doesn't have enough for accessing the account
            23621ul,
            true
        ).SetName("CALL delegated - out of gas");
        yield return new TestCaseData(
            callOpcode,
            GasCostOf.Transaction
            + GasCostOf.ColdAccountAccess
            + GasCostOf.VeryLow * 7,
            false,
            100_000ul,
            false
        ).SetName("CALL not delegated - cold access");
    }
    [TestCaseSource(nameof(AccountAccessGasCases))]
    public void Execute_DifferentAccountAccessOpcodes_ChargesCorrectAccountAccessGas(byte[] code, ulong expectedGas, bool isDelegated, ulong gasLimit, bool shouldRunOutOfGas)
    {
        PrivateKey signer = TestItem.PrivateKeyA;
        PrivateKey sender = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        Address secondDelegation = TestItem.AddressD;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        _stateProvider.CreateAccount(signer.Address, 0);
        if (isDelegated)
        {
            //Delegation points to nothing
            byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes];
            _stateProvider.InsertCode(signer.Address, delegation, Prague.Instance);
        }

        DeployCode(codeSource, code);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithTo(codeSource)
            .WithGasLimit(gasLimit)
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(ulong.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;
        CallOutputTracer estimateGasTracer = new();
        _ = _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), estimateGasTracer);

        Assert.That(estimateGasTracer.GasSpent, Is.EqualTo(expectedGas));
        if (shouldRunOutOfGas)
        {
            Assert.That(estimateGasTracer.Error, Is.EqualTo(EvmExceptionType.OutOfGas.ToString()));
        }
    }

    public static IEnumerable<TestCaseData> CountsAsAccessedCases()
    {
        EthereumEcdsa ethereumEcdsa = new(BlockchainIds.GenericNonRealNetwork);

        yield return new TestCaseData(
             new AuthorizationTuple[]
             {
                 ethereumEcdsa.Sign(TestItem.PrivateKeyA, 1, TestItem.AddressF, 0),
                 ethereumEcdsa.Sign(TestItem.PrivateKeyB, 1, TestItem.AddressF, 0),
             },
             new Address[]
             {
                 TestItem.AddressA,
                 TestItem.AddressB
             }
        ).SetName("Two valid tuples - both addresses accessed");
        yield return new TestCaseData(
             new AuthorizationTuple[]
             {
                 ethereumEcdsa.Sign(TestItem.PrivateKeyA, 1, TestItem.AddressF, 0),
                 ethereumEcdsa.Sign(TestItem.PrivateKeyB, 2, TestItem.AddressF, 0),
             },
             new Address[]
             {
                 TestItem.AddressA,
             }
        ).SetName("One valid and one wrong chainId - only valid address accessed");
        yield return new TestCaseData(
             new AuthorizationTuple[]
             {
                 ethereumEcdsa.Sign(TestItem.PrivateKeyA, 1, TestItem.AddressF, 0),
                 //Bad signature
                 new(1, TestItem.AddressF, 0, new Signature(new byte[65]), TestItem.AddressA)
             },
             new Address[]
             {
                 TestItem.AddressA,
             }
        ).SetName("One valid and one bad signature - only valid address accessed");
    }

    [TestCaseSource(nameof(CountsAsAccessedCases))]
    public void Execute_CombinationOfValidAndInvalidTuples_AddsTheCorrectAddressesToAccessedAddresses(AuthorizationTuple[] tuples, Address[] shouldCountAsAccessed)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(TestItem.AddressB)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(tuples)
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;

        AccessTxTracer txTracer = new();
        TransactionResult result = _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), txTracer);
        Assert.That(txTracer.AccessList?.Select(static a => a.Address), Is.SupersetOf(shouldCountAsAccessed));
    }

    [Test]
    public void Execute_AuthorityAccountExistsOrNot_NonceIsIncrementedByOne([Values] bool accountExists)
    {
        PrivateKey authority = TestItem.PrivateKeyA;
        PrivateKey sender = TestItem.PrivateKeyB;

        if (accountExists)
            _stateProvider.CreateAccount(authority.Address, 0);
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        AuthorizationTuple[] tuples =
        {
            _ethereumEcdsa.Sign(authority, 1, sender.Address, 0),
        };

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(TestItem.AddressB)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(tuples)
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;
        _ = _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), NullTxTracer.Instance);

        Assert.That(_stateProvider.GetNonce(authority.Address), Is.EqualTo(1ul));
    }


    [Test]
    public void Execute_SetNormalDelegationAndThenSetDelegationWithZeroAddress_AccountCodeIsReset()
    {
        PrivateKey authority = TestItem.PrivateKeyA;
        PrivateKey sender = TestItem.PrivateKeyB;

        _stateProvider.CreateAccount(authority.Address, 0);
        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        AuthorizationTuple[] tuples =
        {
            _ethereumEcdsa.Sign(authority, 1, sender.Address, 0),
        };

        Transaction tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(TestItem.AddressB)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(tuples)
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue - 1)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;
        BlockExecutionContext blkCtx = new(block.Header, _specProvider.GetSpec(block.Header));
        _transactionProcessor.Execute(tx, blkCtx, NullTxTracer.Instance);
        _stateProvider.CommitTree(block.Number);

        byte[]? actual = _stateProvider.GetCode(authority.Address).ToArray();
        Assert.That(Eip7702Constants.IsDelegatedCode(actual), Is.True);

        tx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithNonce(1)
            .WithTo(TestItem.AddressB)
            .WithGasLimit(100_000)
            .WithAuthorizationCode(_ethereumEcdsa.Sign(authority, 1, Address.Zero, 1))
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;

        _transactionProcessor.Execute(tx, blkCtx, NullTxTracer.Instance);
        actual = _stateProvider.GetCode(authority.Address).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(Array.Empty<byte>()));
            Assert.That(_stateProvider.HasCode(authority.Address), Is.False);
        }
    }

    [Test]
    public void Execute_EXTCODESIZEOnDelegatedThatTriggersOptimization_ReturnsZeroIfDelegated([Values] bool isDelegated)
    {
        PrivateKey signer = TestItem.PrivateKeyA;
        PrivateKey sender = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;

        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        byte[] code = Prepare.EvmCode
            .Op(Instruction.PUSH0)
            .PushData(signer.Address)
            .Op(Instruction.EXTCODESIZE)
            .Op(Instruction.EQ)
            .Op(Instruction.PUSH0)
            .Op(Instruction.MSTORE8)
            .PushData(1)
            .Op(Instruction.PUSH0)
            .Op(Instruction.RETURN)
            .Done;

        DeployCode(codeSource, code);

        if (isDelegated)
        {
            byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. codeSource.Bytes];
            DeployCode(signer.Address, delegation);
        }

        _stateProvider.Commit(Prague.Instance, true);

        Transaction tx = Build.A.Transaction
            .WithTo(codeSource)
            .WithGasLimit(100_000)
            .SignedAndResolved(_ethereumEcdsa, sender, true)
            .TestObject;
        Block block = Build.A.Block.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithTransactions(tx)
            .WithGasLimit(10000000).TestObject;
        CallOutputTracer tracer = new();
        _ = _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, _specProvider.GetSpec(block.Header)), tracer);

        Assert.That(tracer.ReturnValue, Is.EqualTo(new byte[] { Convert.ToByte(!isDelegated) }));
    }

    [Test]
    public void BuildUp_ExistingEmptyAuthority_GrantsDelegationRefundOnSetCode()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;

        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        BlockExecutionContext blkCtx = CreatePragueBlockContext();
        AuthorizationTuple auth = _ethereumEcdsa.Sign(authority, _specProvider.ChainId, codeSource, 0);

        Snapshot snapshot = _stateProvider.TakeSnapshot();

        _stateProvider.CreateAccount(authority.Address, UInt256.Zero, 0);
        long gasWithEmptyAuthority = BuildUpSetCodeAndGetSpentGas(blkCtx, sender, auth);

        _stateProvider.Restore(snapshot);
        _stateProvider.CreateAccount(authority.Address, UInt256.One, 0);
        long gasWithNonEmptyAuthority = BuildUpSetCodeAndGetSpentGas(blkCtx, sender, auth);

        _stateProvider.Restore(snapshot);
        long gasWithAbsentAuthority = BuildUpSetCodeAndGetSpentGas(blkCtx, sender, auth);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gasWithEmptyAuthority, Is.EqualTo(gasWithNonEmptyAuthority), "existence alone earns the refund - emptiness doesn't matter");
            Assert.That(gasWithEmptyAuthority, Is.LessThan(gasWithAbsentAuthority), "absent authority needs a new account, so it gets no refund");
        }
    }

    [Test]
    public void BuildUp_GhostEmptyAccountFromZeroTransfer_DoesNotGrantDelegationRefundOnSetCode()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;

        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        BlockExecutionContext blkCtx = CreatePragueBlockContext();
        AuthorizationTuple auth = _ethereumEcdsa.Sign(authority, _specProvider.ChainId, codeSource, 0);

        Transaction createGhostTx = Build.A.Transaction
            .WithTo(authority.Address)
            .WithValue(0)
            .WithGasLimit(21_000)
            .SignedAndResolved(_ethereumEcdsa, sender)
            .TestObject;

        AssertSetCodeGasUnaffectedBy(blkCtx, sender, auth, createGhostTx, NullTxTracer.Instance);
    }

    // The internal zero-value CALL that would mint the ghost is handled
    // by two different code paths (fast/full) depending on TxTracer.IsTracingActions
    [Test]
    public void BuildUp_GhostEmptyAccountFromInternalCall_DoesNotGrantDelegationRefundOnSetCode([Values] bool isTracingActions)
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        Address ghostMaker = TestItem.AddressF;

        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        DeployCode(ghostMaker, Prepare.EvmCode.Call(authority.Address, 50_000).Done);

        BlockExecutionContext blkCtx = CreatePragueBlockContext();
        AuthorizationTuple auth = _ethereumEcdsa.Sign(authority, _specProvider.ChainId, codeSource, 0);

        Transaction createGhostTx = Build.A.Transaction
            .WithTo(ghostMaker)
            .WithValue(0)
            .WithGasLimit(100_000)
            .SignedAndResolved(_ethereumEcdsa, sender)
            .TestObject;

        using ITxTracer ghostTxTracer = new ActionsTxTracer(isTracingActions);
        AssertSetCodeGasUnaffectedBy(blkCtx, sender, auth, createGhostTx, ghostTxTracer);
    }

    [Test]
    public void BuildUp_GhostEmptyCoinbaseFromZeroFee_DoesNotGrantDelegationRefundOnSetCode()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;

        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        // beneficiary == authority: a zero-fee tx must not mint an empty ghost coinbase that later earns the refund
        BlockExecutionContext blkCtx = CreatePragueBlockContext(beneficiary: authority.Address);
        AuthorizationTuple auth = _ethereumEcdsa.Sign(authority, _specProvider.ChainId, codeSource, 0);

        Transaction zeroFeeTx = Build.A.Transaction
            .WithTo(TestItem.AddressF)
            .WithValue(0)
            .WithGasPrice(0)
            .WithGasLimit(21_000)
            .SignedAndResolved(_ethereumEcdsa, sender)
            .TestObject;

        AssertSetCodeGasUnaffectedBy(blkCtx, sender, auth, zeroFeeTx, NullTxTracer.Instance);
    }

    [Test]
    public void BuildUp_GhostEmptyAccountFromSelfDestruct_DoesNotGrantDelegationRefundOnSetCode()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;
        Address ghostMaker = TestItem.AddressF;

        _stateProvider.CreateAccount(sender.Address, 1.Ether);
        DeployCode(ghostMaker, Prepare.EvmCode.PushData(authority.Address).Op(Instruction.SELFDESTRUCT).Done);

        BlockExecutionContext blkCtx = CreatePragueBlockContext();
        AuthorizationTuple auth = _ethereumEcdsa.Sign(authority, _specProvider.ChainId, codeSource, 0);

        Transaction createGhostTx = Build.A.Transaction
            .WithTo(ghostMaker)
            .WithValue(0)
            .WithGasLimit(100_000)
            .SignedAndResolved(_ethereumEcdsa, sender)
            .TestObject;

        AssertSetCodeGasUnaffectedBy(blkCtx, sender, auth, createGhostTx, NullTxTracer.Instance);
    }

    [Test]
    public void BuildUp_EmptyAuthorityTouchedByEarlierTx_IsRemovedBeforeSetCode()
    {
        PrivateKey sender = TestItem.PrivateKeyA;
        PrivateKey authority = TestItem.PrivateKeyB;
        Address codeSource = TestItem.AddressC;

        _stateProvider.CreateAccount(sender.Address, 1.Ether);

        BlockExecutionContext blkCtx = CreatePragueBlockContext();
        AuthorizationTuple auth = _ethereumEcdsa.Sign(authority, _specProvider.ChainId, codeSource, 0);

        Snapshot snapshot = _stateProvider.TakeSnapshot();
        long gasWithAbsentAuthority = BuildUpSetCodeAndGetSpentGas(blkCtx, sender, auth);

        _stateProvider.Restore(snapshot);
        _stateProvider.CreateAccount(authority.Address, UInt256.Zero);
        Transaction touchTx = Build.A.Transaction
            .WithTo(authority.Address)
            .WithValue(0)
            .WithGasLimit(21_000)
            .SignedAndResolved(_ethereumEcdsa, sender)
            .TestObject;
        Assert.That(_transactionProcessor.BuildUp(touchTx, blkCtx, NullTxTracer.Instance).TransactionExecuted, Is.True);
        long gasAfterTouch = BuildUpSetCodeAndGetSpentGas(blkCtx, sender, auth, senderNonce: 1);

        Assert.That(gasAfterTouch, Is.EqualTo(gasWithAbsentAuthority), "EIP-161 removes the touched empty authority, so it earns no refund");
    }

    private BlockExecutionContext CreatePragueBlockContext(Address? beneficiary = null)
    {
        BlockHeader header = Build.A.BlockHeader.WithNumber(long.MaxValue)
            .WithTimestamp(MainnetSpecProvider.PragueBlockTimestamp)
            .WithGasLimit(10_000_000)
            .WithBeneficiary(beneficiary ?? Address.Zero)
            .TestObject;

        return new BlockExecutionContext(header, _specProvider.GetSpec(header));
    }

    private long BuildUpSetCodeAndGetSpentGas(in BlockExecutionContext blkCtx, PrivateKey sender, AuthorizationTuple auth, ulong senderNonce = 0)
    {
        Transaction setCodeTx = Build.A.Transaction
            .WithType(TxType.SetCode)
            .WithTo(TestItem.AddressD)
            .WithGasLimit(100_000)
            .WithNonce(senderNonce)
            .WithAuthorizationCode(auth)
            .SignedAndResolved(_ethereumEcdsa, sender)
            .TestObject;

        Assert.That(_transactionProcessor.BuildUp(setCodeTx, blkCtx, NullTxTracer.Instance).TransactionExecuted, Is.True);
        return (long)setCodeTx.SpentGas;
    }

    private void AssertSetCodeGasUnaffectedBy(
        in BlockExecutionContext blkCtx,
        PrivateKey sender,
        AuthorizationTuple auth,
        Transaction scenarioTransaction,
        ITxTracer scenarioTracer)
    {
        Snapshot snapshot = _stateProvider.TakeSnapshot();
        _transactionProcessor.BuildUp(scenarioTransaction, blkCtx, scenarioTracer);
        long gasWithScenario = BuildUpSetCodeAndGetSpentGas(blkCtx, sender, auth, senderNonce: 1);

        _stateProvider.Restore(snapshot);
        long gasWithoutScenario = BuildUpSetCodeAndGetSpentGas(blkCtx, sender, auth);

        Assert.That(gasWithScenario, Is.EqualTo(gasWithoutScenario));
    }

    private void DeployCode(Address codeSource, byte[] code)
    {
        _stateProvider.CreateAccountIfNotExists(codeSource, 0);
        _stateProvider.InsertCode(codeSource, ValueKeccak.Compute(code), code, _specProvider.GetSpec(MainnetSpecProvider.PragueActivation));
    }

    private sealed class AuthorizationPolicyTransactionProcessor(
        ITransactionProcessor.IBlobBaseFeeCalculator blobBaseFeeCalculator,
        ISpecProvider? specProvider,
        IWorldState? worldState,
        IVirtualMachine? virtualMachine,
        ICodeInfoRepository? codeInfoRepository,
        ILogManager? logManager,
        Address rejectedAuthority)
        : EthereumTransactionProcessorBase(blobBaseFeeCalculator, specProvider, worldState, virtualMachine, codeInfoRepository, logManager)
    {
        protected override bool IsAuthorizationAllowed(Address authority, IReleaseSpec spec) => authority != rejectedAuthority;
    }

    private sealed class RefundAndGasTracer : CallOutputTracer
    {
        private long _refund;

        public RefundAndGasTracer()
        {
            IsTracingInstructions = true;
            IsTracingRefunds = true;
        }

        public long? RefundAtFirstOperation { get; private set; }

        public override void ReportRefund(long refund) => _refund += refund;

        public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
            => RefundAtFirstOperation ??= _refund;
    }

    private sealed class InitialRefundTracer : TxTracer
    {
        private long _refund;

        public InitialRefundTracer()
        {
            IsTracingInstructions = true;
            IsTracingRefunds = true;
        }

        public long? RefundAtFirstOperation { get; private set; }

        public override void ReportRefund(long refund) => _refund += refund;

        public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
            => RefundAtFirstOperation ??= _refund;
    }

    private sealed class ActionsTxTracer : TxTracer
    {
        public ActionsTxTracer(bool isTracingActions) => IsTracingActions = isTracingActions;
    }
}
