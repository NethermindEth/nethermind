// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.StateGas;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Facade.Simulate;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.TxDecoders;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State.OverridableEnv;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>End-to-end EIP-8141 outer-loop scenarios through <c>TransactionProcessor.Execute</c>, with a
/// base fee of 0 and 1 wei fees so balance assertions stay simple.</summary>
/// <remarks>A frame transaction found invalid mid-loop is rolled back to the executor's transaction
/// snapshot, so post-rejection assertions see the state the transaction started from.</remarks>
[TestFixture]
public partial class FrameTxProcessorTests
{
    private ISpecProvider _specProvider = null!;
    private OverridableReleaseSpec _spec = null!;
    private ITransactionProcessor _transactionProcessor = null!;
    private IWorldState _stateProvider = null!;
    private IDisposable _worldStateCloser = null!;
    private IReleaseSpec Spec => _specProvider.GenesisSpec;

    private static readonly Address Sender = TestItem.AddressA;
    private static readonly Address Observer = TestItem.AddressB;
    private static readonly Address Recipient = TestItem.AddressC;
    private static readonly Address Beneficiary = TestItem.AddressE;

    // The gas leg of max_cost for a SelfVerify + one DEFAULT frame at a tip of 1 per gas, blob-free, including the
    // EIP-8250 nonce calldata (0xc0 0x80) the fixture prices.
    private const ulong DefaultFrameStateGasLimit = 200_000;
    private const ulong BlobFreeMaxCost = 609_982;

    [SetUp]
    public void Setup()
    {
        // Switched on here so a test can turn either back off and assert its fork gate, not the feature.
        _spec = new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8250Enabled = true, IsEip8272Enabled = true, IsEip7906Enabled = true };
        _specProvider = new TestSpecProvider(_spec);
        _stateProvider = TestWorldStateFactory.CreateForTest();
        _worldStateCloser = _stateProvider.BeginScope(IWorldState.PreGenesis);
        _transactionProcessor = BuildProcessor(_stateProvider, new EthereumCodeInfoRepository(_stateProvider));
    }

    [TearDown]
    public void TearDown() => _worldStateCloser?.Dispose();

    /// <summary>Rebases the fixture on Bogota with only EIP-8360 and the frame-transaction EIPs this fixture runs on.</summary>
    private void UseBogotaWithEip8360() => UseBogotaWithFrames(eip8360: true);

    /// <summary>Rebases the fixture on Bogota with the frame-transaction EIPs this fixture runs on and the given opt-in EIPs.</summary>
    private void UseBogotaWithFrames(bool eip8360 = false, bool eip7851 = false)
    {
        _spec = new OverridableReleaseSpec(Bogota.Instance)
        {
            IsEip8141Enabled = true,
            IsEip8250Enabled = true,
            IsEip8272Enabled = true,
            IsEip7906Enabled = true,
            IsEip8360Enabled = eip8360,
            IsEip7851Enabled = eip7851
        };
        _specProvider = new TestSpecProvider(_spec);
        _transactionProcessor = BuildProcessor(_stateProvider, new EthereumCodeInfoRepository(_stateProvider));
    }

    [Test]
    public void Execute_SimulateReportsGasBeforeRefunds([Values] bool clearStorage, [Values] bool assertReverts)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.SSTORE).Done);
        if (clearStorage)
        {
            _stateProvider.Set(new StorageCell(Observer, 0), (UInt256)1);
            _stateProvider.Commit(Spec);
        }
        DeployContract(Recipient, assertReverts
            ? Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done
            : Prepare.EvmCode.Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient));
        SimulateTxTracer tracer = new(false, tx, 1, TestItem.KeccakA, 1, 0, 0);

        using NativeStateGasTracer stateGasTracer = new(tx, Spec, GethTraceOptions.Default);
        CompositeTxTracer combinedTracer = new(tracer, stateGasTracer);

#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(tx, tracer: combinedTracer).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045
        Assert.That(tracer.TraceResult, Is.Not.Null);
        using GethLikeTxTrace trace = stateGasTracer.BuildResult();
        StateGasTrace gas = (StateGasTrace)trace.CustomTracerResult!.Value;
        bool hasRefund = clearStorage && !assertReverts;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.TraceResult!.MaxUsedGas,
                hasRefund ? Is.GreaterThan(tracer.TraceResult.GasUsed!) : Is.EqualTo(tracer.TraceResult.GasUsed));
            Assert.That(gas.GasRefund, hasRefund ? Is.GreaterThan(0) : Is.Zero);
            Assert.That(gas.GasRefund, Is.EqualTo(tracer.TraceResult.MaxUsedGas - tracer.TraceResult.GasUsed));
            Assert.That(gas.GasRefund, Is.LessThanOrEqualTo(tracer.TraceResult.MaxUsedGas!.Value / RefundHelper.MaxRefundQuotientEIP3529));
        }
    }

    [Test]
    [NonParallelizable]
    public void Execute_FlushesFrameExecutionMetrics()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Done);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        long opCodesBefore = Metrics.OpCodes;
        long sstoreBefore = Metrics.SstoreOpcode;

#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its metrics.
        Assert.That(Process(tx).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Metrics.OpCodes - opCodesBefore, Is.GreaterThan(0), "opcode count");
            Assert.That(Metrics.SstoreOpcode - sstoreBefore, Is.EqualTo(1), "SSTORE count");
        }
    }

    [Test]
    public void FrameTransactions_RequireActivation([Values] bool simulate, [Values] bool enabled)
    {
        _spec.IsEip8141Enabled = enabled;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        TransactionResult result = simulate ? CallAndRestore(tx) : Process(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(enabled));
        if (!enabled)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
                Assert.That(result.ErrorDescription, Does.Contain(TxErrorMessages.InvalidTxType(Spec.Name)));
                Assert.That(_stateProvider.GetNonce(Sender), Is.Zero);
            }
        }
    }

    [Test]
    public void Execute_NonceHigherThanAccount_ReturnsNonceTooHigh()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 5, SelfVerifyFrame());

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooHigh));
            Assert.That(result.ErrorDescription, Does.Contain("nonce too high"));
        }
    }

    [Test]
    public void Execute_NonceLowerThanAccount_ReturnsNonceTooLow()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        _stateProvider.IncrementNonce(Sender);
        _stateProvider.Commit(Spec);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooLow));
            Assert.That(result.ErrorDescription, Does.Contain("nonce too low"));
        }
    }

    [Test]
    public void UnsignedFrameTransaction_RequiresPlaceholderAndSimulation(
        [Values] bool placeholder,
        [Values(ExecutionOptions.CommitAndRestore, ExecutionOptions.None, ExecutionOptions.Commit, ExecutionOptions.BuildUp, ExecutionOptions.SkipValidationAndCommit, ExecutionOptions.FrameValidationPrefixOnly)] ExecutionOptions options)
    {
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        Transaction tx = placeholder
            ? FrameTx(nonce: 0, FrameTxTestFrames.Secp256k1Proof(Sender), FrameTxTestFrames.SelfVerify(50_000), Frame(FrameMode.Sender, target: Recipient, value: 5))
            : FrameTx(nonce: 0, FrameTxTestFrames.SelfVerify(50_000), Frame(FrameMode.Sender, target: Recipient, value: 5));
        Block block = Build.A.Block.WithNumber(1).WithBeneficiary(Beneficiary).WithGasLimit(30_000_000).TestObject;
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));

        TransactionResult result = _transactionProcessor.Process(tx, NullTxTracer.Instance, options);

        using (Assert.EnterMultipleScope())
        {
            bool succeeds = placeholder && options.HasFlag(ExecutionOptions.SkipValidation);
            Assert.That(result.TransactionExecuted, Is.EqualTo(succeeds));
            if (!succeeds)
            {
                Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
                Assert.That(result.ErrorDescription, Does.Contain(placeholder
                    ? FrameTxValidation.ProofClaimDoesNotHold
                    : options == ExecutionOptions.FrameValidationPrefixOnly ? "validation prefix frame reverted" : "VERIFY frame reverted"));
            }
            if (!succeeds || options.HasFlag(ExecutionOptions.Restore))
            {
                Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(0UL));
                Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo((UInt256)1.Ether));
                Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(UInt256.Zero));
            }
        }
    }

    [Test]
    public void Simulate_UnprovenClaim_StillRunsCustomVerifier(
        [Values] bool emptyProof, [Values] bool reverts, [Values] bool simulation)
    {
        DeploySmartSender(reverts ? RevertWithWord(1) : ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, Sender.Bytes, default, emptyProof ? [] : new byte[Eip8141Constants.Secp256k1ProofLength], VerifierProofGas),
            SelfVerifyFrame());
        Block block = Build.A.Block.WithNumber(1).WithBeneficiary(Beneficiary).WithGasLimit(30_000_000).TestObject;
        EthereumTransactionProcessor processor = BuildProcessor(_stateProvider, new EthereumCodeInfoRepository(_stateProvider));
        processor.SkipSenderChecks = simulation;
        processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));

        TransactionResult result = processor.Process(tx, NullTxTracer.Instance, ExecutionOptions.Commit);

        Assert.That(result.TransactionExecuted, Is.EqualTo(simulation && !reverts));
        if (!simulation) Assert.That(result.ErrorDescription, Does.Contain(FrameTxValidation.ProofClaimDoesNotHold));
        else if (reverts) Assert.That(result.ErrorDescription, Does.Contain("VERIFY frame reverted"));
    }

    /// <summary>Enough execution gas for the secp256k1 protocol verifier.</summary>
    private const ulong VerifierProofGas = 10_000;

    [Test]
    public void FrameGasEstimation_DefersEscrowOnlyForRestoredProbes([Values] bool restore)
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient, value: 1));
        Block block = Build.A.Block.WithNumber(1).WithBeneficiary(Beneficiary).WithGasLimit(30_000_000).TestObject;
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
        ExecutionOptions options = ExecutionOptions.FrameGasEstimation
            | (restore ? ExecutionOptions.CommitAndRestore : ExecutionOptions.SkipValidationAndCommit);

        FrameReceiptTracer tracer = new();
        TransactionResult result = _transactionProcessor.Process(tx, tracer, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(restore));
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo((UInt256)1), "no escrow refund may leak");
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(UInt256.Zero));
            Assert.That(_stateProvider.GetBalance(Beneficiary), Is.EqualTo(UInt256.Zero));
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(0UL));
            if (restore) Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            else Assert.That(result.ErrorDescription, Does.Contain("VERIFY frame reverted"));
        }
    }

    [Test]
    public void InvalidProof_ReturnsMalformedTransactionUnlessSimulated([Values] bool simulate)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, TestItem.AddressD.Bytes, default, new byte[65], VerifierProofGas), SelfVerifyFrame());

        TransactionResult result = simulate ? CallAndRestore(tx) : Process(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(simulate));
        if (!simulate)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
                Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
            }
        }
    }

    /// <summary>The default code approves only with empty data and a secp256k1 claim keyed to the target over the canonical
    /// signature hash.</summary>
    /// <remarks>Run as the pool's prefix simulation with the protocol verifier claims pre-evaluated, so only the default code's
    /// checks decide.</remarks>
    [TestCaseSource(nameof(DefaultCodeProofReferences))]
    public void DefaultCodeVerify_ApprovesOnlyAMatchingSecp256k1Proof(TxFrame proof, byte[] verifyData, bool approves)
    {
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        Transaction tx = FrameTx(nonce: 0, proof,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 50_000, UInt256.Zero, verifyData));
        Block block = Build.A.Block.WithNumber(1).WithBeneficiary(Beneficiary).WithGasLimit(30_000_000).TestObject;
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));

        TransactionResult result = _transactionProcessor.Process(tx, NullTxTracer.Instance,
            ExecutionOptions.FrameValidationPrefixOnly | ExecutionOptions.FrameProofsPreVerified);

        Assert.That(result.TransactionExecuted, Is.EqualTo(approves), result.ErrorDescription);
        if (!approves) Assert.That(result.ErrorDescription, Is.EqualTo("validation prefix frame reverted"));
    }

    private static IEnumerable<TestCaseData> DefaultCodeProofReferences()
    {
        byte[] secp256k1Proof = new byte[Eip8141Constants.Secp256k1ProofLength];
        TxFrame matching = FrameTxTestFrames.Secp256k1Proof(Sender);
        byte[] paddedKey = new byte[32];
        Sender.Bytes.CopyTo(paddedKey.AsSpan(12));
        paddedKey[0] = 1;

        yield return new TestCaseData(matching, Array.Empty<byte>(), true).SetName("DefaultCodeVerify_MatchingProof_Approves");
        yield return new TestCaseData(FrameTxTestFrames.Proof(Eip8141Constants.LeanSphincsVerifierAddress, Sender.Bytes, default, new byte[Eip8141Constants.LeanSphincsPublicKeySize + Eip8141Constants.LeanSphincsSignatureSize], FrameTxTestFrames.LeanSphincsProofGas),
            Array.Empty<byte>(), false).SetName("DefaultCodeVerify_WrongVerifier_Reverts");
        yield return new TestCaseData(FrameTxTestFrames.Secp256k1Proof(TestItem.AddressB), Array.Empty<byte>(), false).SetName("DefaultCodeVerify_WrongKey_Reverts");
        yield return new TestCaseData(FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, paddedKey, default, secp256k1Proof, FrameTxTestFrames.Secp256k1ProofGas),
            Array.Empty<byte>(), false).SetName("DefaultCodeVerify_KeyWithNonZeroPadding_Reverts");
        yield return new TestCaseData(FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, Sender.Bytes, TestItem.KeccakA.Bytes, secp256k1Proof, FrameTxTestFrames.Secp256k1ProofGas),
            Array.Empty<byte>(), false).SetName("DefaultCodeVerify_ExplicitMsg_Reverts");
        // The former one-byte proof index: data must now be empty.
        yield return new TestCaseData(matching, new byte[] { 0 }, false).SetName("DefaultCodeVerify_ProofIndexData_Reverts");
        yield return new TestCaseData(matching, new byte[] { 0, 0 }, false).SetName("DefaultCodeVerify_TwoByteData_Reverts");
    }

    [Test]
    public void Execute_ProofFrameClaim_InvalidatesTheTransactionUnlessItHolds([Values] bool explicitMsg, [Values] bool holds)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx;
        if (explicitMsg)
        {
            TxFrame proof = FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 7);
            byte[] data = proof.Data.ToArray();
            if (!holds) data[63] ^= 1;
            tx = FrameTx(nonce: 0, new TxFrame(FrameMode.Proof, proof.Flags, proof.Target, proof.ExecutionGasLimit, UInt256.Zero, data), SelfVerifyFrame());
        }
        else
        {
            tx = FrameTx(nonce: 0, FrameTxTestFrames.Secp256k1Proof(TestItem.AddressB), SelfVerifyFrame());
            FrameTxTestFrames.SignSecp256k1(tx, holds ? TestItem.PrivateKeyB : TestItem.PrivateKeyC);
        }

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(holds), result.ErrorDescription);
        if (!holds) AssertProofClaimDoesNotHold(result);
    }

    /// <summary>A signer recovered ahead of execution settles a secp256k1 proof frame without running the verifier, and
    /// only over the message it was recovered against.</summary>
    [TestCase(true, true, true, TestName = "Execute_PreRecoveredSigner_MatchingTheKey_Holds")]
    [TestCase(true, false, false, TestName = "Execute_PreRecoveredSigner_OtherThanTheKey_DoesNotHold")]
    [TestCase(false, false, true, TestName = "Execute_PreRecoveredOverAnotherMessage_IsIgnored")]
    public void Execute_PreRecoveredSecp256k1Signer_SettlesTheProofFrame(bool sameMessage, bool matchingSigner, bool holds)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Secp256k1Proof(TestItem.AddressB), SelfVerifyFrame());
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyB);
        ValueHash256 message = sameMessage ? FrameTxSigHash.ComputeValue(tx) : Keccak.Compute("another message"u8).ValueHash256;
        tx.Frames![0].SetSecp256k1Recovery(in message, matchingSigner ? TestItem.AddressB : TestItem.AddressC);

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(holds), result.ErrorDescription);
        if (!holds) AssertProofClaimDoesNotHold(result);
    }

    /// <summary>A secp256k1 proof frame with a zero <c>msg</c> proves the signature hash of its length, so a 40-byte one fails
    /// the 32-byte <c>msg</c> the verifier needs even when signed over the 32-byte hash.</summary>
    [TestCase(32, true)]
    [TestCase(40, false)]
    public void Execute_Secp256k1ZeroMsg_ProvesTheSigHashOfItsLength(int msgLength, bool executed)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress,
            TestItem.AddressB.Bytes, new byte[msgLength], new byte[Eip8141Constants.Secp256k1ProofLength],
            FrameTxTestFrames.Secp256k1ProofGas), SelfVerifyFrame());
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyB);

        Assert.That(Process(tx).TransactionExecuted, Is.EqualTo(executed));
    }

    /// <summary>A contract verifier's claim holds if and only if the call succeeds; it is called by <c>ENTRY_POINT</c>
    /// with <c>k || m || key || msg || proof</c>, the signature hash of that length standing in for a <c>msg</c> of 32 or 40
    /// zero bytes after a key of any length and a zero <c>msg</c> of any other length passed as is.</summary>
    [Test]
    public void Execute_ContractVerifier_ClaimHoldsIfTheCallSucceedsOnTheResolvedCalldata(
        [Values] bool succeeds, [Values] bool formerProtocolAddress, [Values(32, 48)] int keyLength, [Values(32, 33, 40, 41, 64)] int msgLength)
    {
        Address verifier = formerProtocolAddress ? Address.FromNumber(0x81a2) : TestItem.AddressD;
        byte[] key = new byte[keyLength];
        Sender.Bytes.CopyTo(key.AsSpan(keyLength - Address.Size));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Proof(verifier, key, new byte[msgLength], [0xde, 0xad, 0xbe, 0xef], 50_000), SelfVerifyFrame());
        byte[] calldata = tx.Frames![0].Data.ToArray();
        if (msgLength is 32 or 40) FrameTxSigHash.Compute(tx, calldata.AsSpan(TxFrame.ClaimHeaderLength + keyLength, msgLength));
        byte[] calldataMatches = Prepare.EvmCode
            .Op(Instruction.CALLDATASIZE).PushData(0).PushData(0).Op(Instruction.CALLDATACOPY)
            .Op(Instruction.CALLDATASIZE).PushData(0).Op(Instruction.KECCAK256)
            .PushData(Keccak.Compute(calldata).BytesToArray()).Op(Instruction.EQ)
            .Op(Instruction.CALLVALUE).Op(Instruction.ISZERO).Op(Instruction.AND).Done;
        DeployContract(verifier, BranchOnStackTop(calldataMatches,
            succeeds ? Prepare.EvmCode.Op(Instruction.STOP).Done : RevertWithWord(1),
            RevertWithWord(0)));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(succeeds), result.ErrorDescription);
        if (!succeeds) AssertProofClaimDoesNotHold(result);
    }

    [TestCase(false, TestName = "Execute_ProofFrameOnACodelessVerifier_Reverts")]
    [TestCase(true, TestName = "Execute_ProofFrameOnADelegatedVerifier_Halts")]
    public void Execute_ProofFrameOnAVerifierWithoutOwnCode_InvalidatesTheTransaction(bool delegated)
    {
        Address verifier = TestItem.AddressD;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        // A delegation to code that would succeed, so only the delegation itself can fail the claim.
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
        if (delegated) DeployContract(verifier, [.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]);
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], 50_000), SelfVerifyFrame());

        AssertProofClaimDoesNotHold(Process(tx));
    }

    /// <summary>A proof frame is charged its whole execution limit and no state gas, whatever its verifier uses.</summary>
    [Test]
    public void Execute_ProofFrame_ChargedItsFullExecutionLimit([Values] bool contractVerifier)
    {
        const ulong limit = 50_000;
        Address verifier = TestItem.AddressD;
        DeployContract(verifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        TxFrame proof = contractVerifier
            ? FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], limit)
            : FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 7, limit);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(FrameTx(nonce: 0, proof, SelfVerifyFrame()), tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![0].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[0].ExecutionGasUsed, Is.EqualTo(limit));
            Assert.That(tracer.FrameReceipts[0].StateGasUsed, Is.Zero);
        }
    }

    /// <summary>A proof frame runs under its own access sets: a contract verifier is cold even when an earlier proof frame
    /// called it, while a precompile is always warm.</summary>
    [TestCase(false, 0UL, true, TestName = "Execute_ContractVerifierCalledBefore_AtItsColdCost_Holds")]
    [TestCase(false, 1UL, false, TestName = "Execute_ContractVerifierCalledBefore_BelowItsColdCost_DoesNotHold")]
    [TestCase(true, 0UL, true, TestName = "Execute_PrecompileVerifier_AtItsWarmCostPlusItsGas_Holds")]
    [TestCase(true, 1UL, false, TestName = "Execute_PrecompileVerifier_BelowItsWarmCostPlusItsGas_DoesNotHold")]
    public void Execute_ProofFrameEntryCharge(bool precompile, ulong shortfall, bool holds)
    {
        Address verifier = TestItem.AddressD;
        DeployContract(verifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = precompile
            ? FrameTx(nonce: 0, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 7, FrameTxTestFrames.Secp256k1ProofGas - shortfall), SelfVerifyFrame())
            : FrameTx(nonce: 0,
                FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], 50_000),
                FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakB.Bytes, [1], Eip8038Constants.ColdAccountAccess - shortfall),
                SelfVerifyFrame());

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(holds), result.ErrorDescription);
        if (!holds) AssertProofClaimDoesNotHold(result);
    }

    [Test]
    public void Execute_ProofFrame_WarmsNothingForLaterFrames()
    {
        Address verifier = TestItem.AddressD;
        Address otherVerifier = TestItem.AddressF;
        DeployContract(verifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(otherVerifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(verifier).Op(Instruction.BALANCE).Op(Instruction.POP).Op(Instruction.STOP).Done);

        ulong ObserverGas(ulong nonce, Address calledVerifier)
        {
            FrameReceiptTracer tracer = new();
            TransactionResult result = Process(FrameTx(nonce,
                FrameTxTestFrames.Proof(calledVerifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], 50_000),
                SelfVerifyFrame(),
                Frame(FrameMode.Default, target: Observer)), tracer: tracer);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            return tracer.FrameReceipts![2].ExecutionGasUsed;
        }

        Assert.That(ObserverGas(0, verifier), Is.EqualTo(ObserverGas(1, otherVerifier)),
            "the later frame's BALANCE of the verifier stays cold");
    }

    [TestCaseSource(nameof(PureContextCases))]
    public void Execute_ContractVerifier_RunsInThePureContext(byte[] code, bool holds)
    {
        // Active, so its opcodes halt because the pure context does not admit them rather than because they are undefined.
        _spec.IsEip7979Enabled = true;
        Address verifier = TestItem.AddressD;
        DeployContract(verifier, code);
        DeployContract(Observer, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], 100_000), SelfVerifyFrame());

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(holds), result.ErrorDescription);
        if (!holds) AssertProofClaimDoesNotHold(result);
    }

    /// <summary>Under EIP-8151 ecRecover's output depends on the recovered account's state, so the pure context refuses it.</summary>
    [Test]
    public void Execute_ContractVerifier_StaticCallToEcRecover_HaltsUnderEip8151([Values] bool eip8151)
    {
        _spec.IsEip8151Enabled = eip8151;
        Address verifier = TestItem.AddressD;
        DeployContract(verifier, Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(ECRecoverPrecompile.Address)
            .PushData(10_000).Op(Instruction.STATICCALL).Op(Instruction.POP).Op(Instruction.STOP).Done);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], 100_000), SelfVerifyFrame());

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(!eip8151), result.ErrorDescription);
        if (eip8151) AssertProofClaimDoesNotHold(result);
    }

    private static IEnumerable<TestCaseData> PureContextCases()
    {
        foreach (Instruction banned in (Instruction[])[
            Instruction.SLOAD, Instruction.ADDRESS, Instruction.CALLER, Instruction.ORIGIN, Instruction.BALANCE, Instruction.TIMESTAMP,
            Instruction.NUMBER, Instruction.BLOBHASH, Instruction.TXPARAM, Instruction.HASCLAIM, Instruction.FRAMEDATALOAD,
            Instruction.APPROVE, Instruction.CALL, Instruction.DELEGATECALL, Instruction.EXTCODESIZE])
        {
            yield return new TestCaseData(OperandsThen(banned), false).SetName($"PureContext_{banned}_Halts");
        }

        foreach (Instruction admitted in (Instruction[])[Instruction.CALLVALUE, Instruction.GAS, Instruction.CALLDATASIZE, Instruction.KECCAK256])
        {
            yield return new TestCaseData(OperandsThen(admitted), true).SetName($"PureContext_{admitted}_Runs");
        }

        yield return new TestCaseData(StaticCallSucceeds(IdentityPrecompile.Address), true).SetName("PureContext_STATICCALLToAPrecompile_Runs");
        yield return new TestCaseData(StaticCallSucceeds(Observer), false).SetName("PureContext_STATICCALLToAContract_Halts");

        // An instruction a later EIP introduces halts unless that EIP admits it.
        byte[] subroutine =
        [
            (byte)Instruction.PUSH1, 5, (byte)Instruction.JUMP,
            (byte)Instruction.CALLDEST, (byte)Instruction.RETURNSUB,
            (byte)Instruction.JUMPDEST, (byte)Instruction.PUSH1, 3, (byte)Instruction.CALLSUB,
        ];
        yield return new TestCaseData(subroutine, false).SetName("PureContext_CALLSUBOfALaterEip_Halts");
        // Untraced PUSH2 runs a following CALLSUB itself, so the pair must halt as CALLSUB alone does.
        byte[] fusedSubroutine = [(byte)Instruction.PUSH2, 0, 4, (byte)Instruction.CALLSUB, (byte)Instruction.CALLDEST, (byte)Instruction.STOP];
        yield return new TestCaseData(fusedSubroutine, false).SetName("PureContext_PUSH2FusedCALLSUB_Halts");

        // A precompile call that runs short of gas fails as an ordinary call does, without halting the frame.
        foreach ((IPrecompile precompile, Address address) in ((IPrecompile, Address)[])[
            (ECRecoverPrecompile.Instance, ECRecoverPrecompile.Address), (Sha256Precompile.Instance, Sha256Precompile.Address)])
        {
            ulong cost = precompile.BaseGasCost(Eip8141Prototype.Instance) + precompile.DataGasCost(ReadOnlyMemory<byte>.Empty, Eip8141Prototype.Instance);
            foreach (ulong gas in (ulong[])[cost - 1, cost])
            {
                yield return new TestCaseData(Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(address).PushData(gas)
                    .Op(Instruction.STATICCALL).Op(Instruction.POP).Op(Instruction.STOP).Done, true).SetName($"PureContext_STATICCALLTo{precompile.Name}With{gas}Gas_Runs");
            }
        }

        // Zero operands below the opcode, so every opcode under test finds what it pops.
        static byte[] OperandsThen(Instruction opcode) => Prepare.EvmCode
            .PushData(0).PushData(0).PushData(0).PushData(0).PushData(0).PushData(0).PushData(0)
            .Op(opcode).Op(Instruction.STOP).Done;

        static byte[] StaticCallSucceeds(Address target) => BranchOnStackTop(
            Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(target).PushData(10_000).Op(Instruction.STATICCALL).Done,
            Prepare.EvmCode.Op(Instruction.STOP).Done,
            RevertWithWord(0));
    }

    /// <summary>A simulation, which runs before any proof exists, takes a failing claim as holding unless its frame ran out
    /// of gas, so a gas search still sizes the frame.</summary>
    [TestCase(false, true, TestName = "Simulate_ContractVerifierReverts_ClaimTakenAsHolding")]
    [TestCase(true, false, TestName = "Simulate_ContractVerifierOutOfGas_ClaimDoesNotHold")]
    public void Simulate_FailingContractVerifier_TakenAsHoldingUnlessOutOfGas(bool outOfGas, bool executes)
    {
        Address verifier = TestItem.AddressD;
        DeployContract(verifier, outOfGas ? Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done : RevertWithWord(0));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], 50_000), SelfVerifyFrame());

        TransactionResult result = CallAndRestore(tx);

        Assert.That(result.TransactionExecuted, Is.EqualTo(executes), result.ErrorDescription);
        if (!executes) AssertProofClaimDoesNotHold(result);
    }

    /// <summary>A leanSPHINCS verifier that cannot reach a verdict is a fault of the node: it escapes transaction execution
    /// rather than invalidating the transaction.</summary>
    [Test]
    public void Execute_LeanSphincsBackendFault_EscapesTransactionExecution()
    {
        Dictionary<AddressAsKey, CodeInfo> precompiles = new(new EthereumPrecompileProvider().GetPrecompiles())
        {
            [Eip8141Constants.LeanSphincsVerifierAddress] = new(new LeanSphincsProtocolVerifier(new FaultingLeanSphincsVerifier()))
        };
        EthereumTransactionProcessor processor = BuildProcessor(_stateProvider,
            new CacheCodeInfoRepository(_stateProvider, new FixedPrecompileProvider(precompiles.ToFrozenDictionary()), new StaticCodeCache(16)));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakB.Bytes),
            SelfVerifyFrame());

        Assert.That(() => Process(processor, tx), Throws.TypeOf<LeanBackendException>());
    }

    private static void AssertProofClaimDoesNotHold(TransactionResult result)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
        }
    }

    private sealed class FaultingLeanSphincsVerifier : ILeanSphincsVerifier
    {
        public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
            throw new LeanBackendException("backend missing");
    }

    private sealed class FixedPrecompileProvider(FrozenDictionary<AddressAsKey, CodeInfo> precompiles) : IPrecompileProvider
    {
        public FrozenDictionary<AddressAsKey, CodeInfo> GetPrecompiles() => precompiles;
    }

    [Test]
    public void Execute_NoFrameSetsPayer_TransactionInvalid()
    {
        DeploySmartSender(Prepare.EvmCode.Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0, Frame(FrameMode.Default));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
        }
    }

    /// <summary>Pins the rollback this fixture's remarks describe: a frame that ran and wrote state before
    /// the transaction turned out invalid leaves nothing behind.</summary>
    [Test]
    public void Execute_FrameTxThatNeverSetsAPayer_RollsBackTheStateItsFramesWrote()
    {
        // Execution is approved but payment never is, so the SENDER frame runs and only the payer check
        // at the end of the loop rejects the transaction.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        UInt256 balanceBefore = _stateProvider.GetBalance(Sender);

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            Frame(FrameMode.Sender, target: Observer));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(result.ErrorDescription, Does.Contain("never set a payer"),
                "rejection is the payer gate at the end of the loop, so the SENDER frame ran and its write was made before the rollback");
            AssertStorage(Observer, 0, UInt256.Zero, "the SENDER frame's write is rolled back with the transaction");
            Assert.That(_stateProvider.GetNonce(Sender), Is.Zero);
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo(balanceBefore));
        }
    }

    // The spec reserves max(standard_gas_limit, calldata_floor_gas) rather than invalidating.
    [Test]
    public void Execute_FramesReserveLessGasThanTheCalldataFloor_StillExecutes()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] frameData = new byte[40_000];
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            new TxFrame(FrameMode.Sender, 0, Recipient, gasLimit: 0, UInt256.Zero, frameData));

        Assert.That(Process(tx).TransactionExecuted, Is.True);
    }

    [Test]
    public void Execute_SelfVerifyApprovesExecutionAndPayment_ChargesPayerAndIncrementsNonce()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        TxFrame frame = SelfVerifyFrame();
        Transaction tx = FrameTx(nonce: 0, frame);

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1UL));
        }
        // The payer is charged the spent gas only: unused gas is refunded.
        UInt256 balance = _stateProvider.GetBalance(Sender);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(balance, Is.LessThan(1.Ether), "payer charged");
            Assert.That(balance, Is.GreaterThan(1.Ether - (UInt256)frame.GasLimit), "unused gas refunded");
        }
    }

    // A pre-warm worker runs on its own thread against parent state, so its gas is speculative; block
    // validation sums tx.BlockGasUsed into the block's execution-gas dimension, so only the main thread writes it.
    [TestCase(true, TestName = "Warmup_LeavesBlockGasUsedAlone")]
    [TestCase(false, TestName = "Execute_PublishesBlockGasUsed")]
    public void FrameTxBlockGasUsedIsWrittenByTheExecutingPathOnly(bool warmup)
    {
        const ulong sentinel = 123_456_789;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());
        tx.BlockGasUsed = sentinel;
        tx.SpentGas = sentinel;

        Block block = Build.A.Block.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        BlockExecutionContext context = new(block.Header, Spec);
        TransactionResult result = warmup
            ? _transactionProcessor.Warmup(tx, context, NullTxTracer.Instance)
            : _transactionProcessor.Execute(tx, context, NullTxTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, "must reach settlement, else this pins nothing");
            Assert.That(tx.BlockGasUsed, warmup ? Is.EqualTo(sentinel) : Is.Not.EqualTo(sentinel));
            Assert.That(tx.SpentGas, warmup ? Is.EqualTo(sentinel) : Is.Not.EqualTo(sentinel));
        }
    }

    public enum WarmupTracer { Null, Cancellable, CancellableReceipt, CancellableState, CancellableStorage, CancellableActions, Composite, CollectingLogs }

    private sealed class LogCollectingTracer : TxTracer
    {
        public override bool IsCollectingLogs => true;
    }

    // Nobody observes a prewarm, so its logs are never materialised; a wrapper that traces receipts or state observes them.
    [TestCase(WarmupTracer.Null, true, TestName = "Warmup_NullTracer_SuppressesLogs")]
    [TestCase(WarmupTracer.Cancellable, true, TestName = "Warmup_CancellableNullTracer_SuppressesLogs")]
    [TestCase(WarmupTracer.CancellableReceipt, false, TestName = "Warmup_CancellableReceiptTracer_KeepsLogs")]
    [TestCase(WarmupTracer.CancellableState, false, TestName = "Warmup_CancellableStateTracer_KeepsLogs")]
    [TestCase(WarmupTracer.CancellableStorage, false, TestName = "Warmup_CancellableStorageTracer_KeepsLogs")]
    [TestCase(WarmupTracer.CancellableActions, false, TestName = "Warmup_CancellableActionTracer_KeepsLogs")]
    [TestCase(WarmupTracer.Composite, true, TestName = "Warmup_CompositeNullTracer_SuppressesLogs")]
    [TestCase(WarmupTracer.CollectingLogs, false, TestName = "Warmup_LogCollectingTracer_KeepsLogs")]
    public void Warmup_SuppressesLogsOnlyWithoutAnObservingTracer(WarmupTracer kind, bool suppressed)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());
        EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        EthereumTransactionProcessor processor = new(BlobBaseFeeCalculator.Instance, _specProvider, _stateProvider, virtualMachine,
            new EthereumCodeInfoRepository(_stateProvider), LimboLogs.Instance);
        Block block = Build.A.Block.WithNumber(1).WithBeneficiary(Beneficiary).WithTransactions(tx).WithGasLimit(30_000_000).TestObject;
        ITxTracer tracer = kind switch
        {
            WarmupTracer.Null => NullTxTracer.Instance,
            WarmupTracer.Cancellable => new CancellationTxTracer(NullTxTracer.Instance),
            WarmupTracer.CancellableReceipt => new CancellationTxTracer(NullTxTracer.Instance) { IsTracingReceipt = true },
            WarmupTracer.CancellableState => new CancellationTxTracer(NullTxTracer.Instance) { IsTracingState = true },
            WarmupTracer.CancellableStorage => new CancellationTxTracer(NullTxTracer.Instance) { IsTracingStorage = true },
            WarmupTracer.CancellableActions => new CancellationTxTracer(NullTxTracer.Instance) { IsTracingActions = true },
            WarmupTracer.Composite => new CompositeTxTracer(NullTxTracer.Instance),
            WarmupTracer.CollectingLogs => new LogCollectingTracer(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        TransactionResult result = processor.Warmup(tx, new BlockExecutionContext(block.Header, Spec), tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, "must run a frame, else this pins nothing");
            Assert.That(virtualMachine.TxExecutionContext.SuppressLogs, Is.EqualTo(suppressed));
        }
    }

    [Test]
    public void Execute_FrameCreatesAndSelfDestructsContractInSameTx_DeletesTheCreatedAccount()
    {
        _spec.IsEip4758Enabled = false;
        UInt256 endowment = 3;
        byte[] childInitCode = Prepare.EvmCode.PushData(Recipient).Op(Instruction.SELFDESTRUCT).Done;
        byte[] salt = new byte[32];
        Address child = ContractAddress.From(Observer, salt, childInitCode);

        _stateProvider.CreateAccount(Recipient, 1);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Create2(childInitCode, salt, endowment).Op(Instruction.POP).Op(Instruction.STOP).Done, endowment);

        TransactionResult result = Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, "frame tx creating and self-destructing a contract still executes");
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((UInt256)1 + endowment), "the endowed child was created and its self-destruct transferred the balance, so a vacuous pass where the CREATE2 never ran is ruled out");
            Assert.That(_stateProvider.AccountExists(child), Is.False, "a contract created and self-destructed in the same frame tx must be finalized and deleted per EIP-6780, not left in state");
        }
    }

    [Test]
    public void Execute_FrameTargetSelfDestructs_SendsTheBalanceAndKeepsTheCode([Values] bool eip4758)
    {
        _spec.IsEip4758Enabled = eip4758;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(Recipient).Op(Instruction.SELFDESTRUCT).Done, 5);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((UInt256)5));
            Assert.That(_stateProvider.GetBalance(Observer), Is.EqualTo(UInt256.Zero));
            Assert.That(_stateProvider.IsContract(Observer), Is.True);
        }
    }

    [Test]
    public void Execute_FrameCreatesAndSelfDestructsContractInSameTxUnderEip4758_KeepsTheCreatedAccount()
    {
        _spec.IsEip4758Enabled = true;
        byte[] runtime = Prepare.EvmCode.PushData(Recipient).Op(Instruction.SELFDESTRUCT).Done;
        byte[] init = Prepare.EvmCode.ForInitOf(runtime).Done;
        byte[] salt = new byte[32];
        Address child = ContractAddress.From(Observer, salt, init);

        _stateProvider.CreateAccount(Recipient, 1);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Create2(init, salt, 3).Op(Instruction.POP).Call(child, 100_000).Op(Instruction.STOP).Done, 3);

        TransactionResult result = Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer, stateGasLimit: 1_000_000)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((UInt256)4));
            Assert.That(_stateProvider.IsContract(child), Is.True);
        }
    }

    [Test]
    public void Execute_FrameTcreatesContract_KeepsOnlyItsBalanceAfterTheFrameTx()
    {
        UseBogotaWithEip8360();
        byte[] runtime = [(byte)Instruction.PUSH0];
        byte[] init = Prepare.EvmCode.ForInitOf(runtime).Done;
        byte[] salt = new byte[32];
        Address tcreated = ContractAddress.FromTransientCreate(Observer, salt, init);

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.TCreate(init, salt, 2).Op(Instruction.POP).Op(Instruction.STOP).Done, 10);

        TransactionResult result = Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetBalance(Observer), Is.EqualTo((UInt256)8), "the TCREATE ran and moved its endowment");
            Assert.That(_stateProvider.GetBalance(tcreated), Is.EqualTo((UInt256)2), "EIP-8360 keeps the balance");
            Assert.That(_stateProvider.GetNonce(tcreated), Is.EqualTo(0UL), "EIP-8360 resets the nonce at the end of the frame tx");
            Assert.That(_stateProvider.IsContract(tcreated), Is.False, "EIP-8360 drops the code at the end of the frame tx");
        }
    }

    // EIP-7851: a later frame follows the delegation an earlier one set with SETSELFDELEGATE; a reverted frame
    // reverts the write with its other state changes.
    [Test]
    public void Execute_SetSelfDelegateInAFrame_LaterFrameRunsTheNewDelegate([Values] bool firstFrameReverts)
    {
        UseBogotaWithFrames(eip7851: true);
        Address wallet = TestItem.AddressD;
        Address newDelegate = TestItem.AddressF;
        Address reverter = TestItem.AddressE;
        byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. wallet.Bytes];
        // Redelegates only when called without calldata, so the second frame, which passes some, cannot redelegate itself.
        byte[] redelegate = Prepare.EvmCode.SETSELFDELEGATE(newDelegate).Done;
        DeployContract(wallet, [.. Prepare.EvmCode.CALLDATASIZE().PushData((byte)(4 + redelegate.Length)).Op(Instruction.JUMPI).Done,
            .. redelegate, (byte)Instruction.JUMPDEST]);
        DeployContract(newDelegate, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).STOP().Done);
        DeployContract(reverter, Prepare.EvmCode.Call(Observer, 100_000).POP().REVERT(0, 0).Done);
        DeployContract(Observer, delegation);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        TransactionResult result = Process(FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: firstFrameReverts ? reverter : Observer), Frame(FrameMode.Sender, target: Observer, data: [1])));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetCode(Observer).ToArray(),
                Is.EqualTo(firstFrameReverts ? delegation : (byte[])[.. Eip7851Constants.DelegationHeader, .. newDelegate.Bytes]), "delegation");
            _stateProvider.Get(new StorageCell(Observer, UInt256.Zero), out UInt256 marker);
            Assert.That(marker, Is.EqualTo(firstFrameReverts ? UInt256.Zero : UInt256.One), "the second frame ran the new delegate");
        }
    }

    // EIP-7851 changes code during execution, so a later frame reaching the same account, through a call or as its
    // target, runs a delegate that the prestate tracer must record too.
    [Test]
    public void Execute_SetSelfDelegateInAFrameTracedWithPrestateTracer_RecordsTheNewDelegate([Values] bool framesTargetTheAccount)
    {
        UseBogotaWithFrames(eip7851: true);
        Address wallet = TestItem.AddressD;
        Address newDelegate = TestItem.AddressF;
        Address caller = TestItem.AddressE;
        DeployContract(wallet, Prepare.EvmCode.SETSELFDELEGATE(newDelegate).Done);
        DeployContract(newDelegate, Prepare.EvmCode.STOP().Done);
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. wallet.Bytes]);
        DeployContract(caller, Prepare.EvmCode.Call(Observer, 100_000).POP().STOP().Done);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        Address target = framesTargetTheAccount ? Observer : caller;
        using JsonDocument document = TraceThroughReceiptsTracer(FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: target), Frame(FrameMode.Sender, target: target)), PrestateOptions(diffMode: false), UInt256.Zero, out _);

        Assert.That(document.RootElement.TryGetProperty(newDelegate.ToString(), out _), Is.True);
    }

    private static readonly Address SetDelegateTarget = TestItem.AddressF;

    /// <summary>EIP-8141 set-delegate data: <c>SET_DELEGATE_SELECTOR || <paramref name="delegateAddress"/> || <paramref name="name"/></c>.</summary>
    private static byte[] SetDelegateData(Address delegateAddress, byte[]? name = null) =>
        [Eip8141Constants.SetDelegateSelector, .. delegateAddress.Bytes, .. name ?? []];

    /// <summary>A codeless sender's self-signed transaction: self-verify, then <paramref name="frames"/>.</summary>
    private static Transaction SelfSignedFrameTx(params TxFrame[] frames) => SelfSignedFrameTx(null, frames);

    /// <summary>As <see cref="SelfSignedFrameTx(TxFrame[])"/>, plus a canonical-hash signature by <paramref name="cosigner"/> if given.</summary>
    private static Transaction SelfSignedFrameTx(PrivateKey? cosigner, params TxFrame[] frames)
    {
        Transaction tx = FrameTx(nonce: 0, cosigner is null
            ? [FrameTxTestFrames.Secp256k1Proof(Sender), SelfVerifyFrame(), .. frames]
            : [FrameTxTestFrames.Secp256k1Proof(Sender), FrameTxTestFrames.Secp256k1Proof(cosigner.Address), SelfVerifyFrame(), .. frames]);
        if (cosigner is not null) FrameTxTestFrames.SignSecp256k1(tx, cosigner, proofIndex: 1);
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
        return tx;
    }

    /// <summary>Funds the codeless sender and deploys a delegate that marks slot 0 of whoever runs it.</summary>
    private void SetUpCodelessSenderAndMarkingDelegate()
    {
        _stateProvider.CreateAccount(Sender, 1.Ether);
        DeployContract(SetDelegateTarget, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).STOP().Done);
    }

    private UInt256 SenderMarker()
    {
        _stateProvider.Get(new StorageCell(Sender, UInt256.Zero), out UInt256 marker);
        return marker;
    }

    // EIP-8141 + EIP-7851: the default code of a SENDER frame to the codeless sender applies SETSELFDELEGATE, so the
    // next frame already runs the delegate. Without EIP-7851 the frame runs empty code and the sender stays codeless.
    [Test]
    public void Execute_SetDelegateFromCodelessSender_DelegatesTheSenderBeforeTheNextFrame([Values] bool eip7851)
    {
        UseBogotaWithFrames(eip7851: eip7851);
        SetUpCodelessSenderAndMarkingDelegate();

        TransactionResult result = Process(SelfSignedFrameTx(
            Frame(FrameMode.Sender, data: SetDelegateData(SetDelegateTarget)),
            Frame(FrameMode.Sender)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetCode(Sender).ToArray(),
                Is.EqualTo(eip7851 ? (byte[])[.. Eip7851Constants.DelegationHeader, .. SetDelegateTarget.Bytes] : Array.Empty<byte>()), "sender code");
            Assert.That(SenderMarker(), Is.EqualTo(eip7851 ? UInt256.One : UInt256.Zero), "the next frame ran the delegate");
        }
    }

    public enum SetDelegateRefusal
    {
        /// <summary>One byte past <c>SET_DELEGATE_DATA_LENGTH</c>: reverts.</summary>
        LongData,
        /// <summary>An ABI-padded address, 12 bytes past <c>SET_DELEGATE_DATA_LENGTH</c>: reverts.</summary>
        AbiEncodedData,
        /// <summary>The zero delegate: reverts.</summary>
        ZeroDelegate,
        /// <summary>A state budget below the indicator's state gas, with no execution gas to spill into: halts.</summary>
        StateGasShort,
        /// <summary>The atomic batch's next frame reverts, unrolling the write.</summary>
        BatchPartnerReverts,
    }

    // A revert consumes only the entry access, a halt all of the frame's execution gas; neither keeps state gas.
    [TestCase(SetDelegateRefusal.LongData, Eip8038Constants.WarmAccess)]
    [TestCase(SetDelegateRefusal.AbiEncodedData, Eip8038Constants.WarmAccess)]
    [TestCase(SetDelegateRefusal.ZeroDelegate, Eip8038Constants.WarmAccess)]
    [TestCase(SetDelegateRefusal.StateGasShort, Eip8038Constants.WarmAccess + Eip7851Constants.SetSelfDelegateWriteGas)]
    [TestCase(SetDelegateRefusal.BatchPartnerReverts, null)]
    public void Execute_SetDelegateRefused_LeavesTheSenderCodeless(SetDelegateRefusal refusal, ulong? frameGasUsed)
    {
        UseBogotaWithFrames(eip7851: true);
        SetUpCodelessSenderAndMarkingDelegate();
        Address reverter = TestItem.AddressE;
        DeployContract(reverter, Prepare.EvmCode.REVERT(0, 0).Done);
        byte[] data = SetDelegateData(refusal == SetDelegateRefusal.ZeroDelegate ? Address.Zero : SetDelegateTarget);
        if (refusal == SetDelegateRefusal.LongData) data = [.. data, 0];
        if (refusal == SetDelegateRefusal.AbiEncodedData) data = [.. data[..sizeof(uint)], .. new byte[12], .. data[sizeof(uint)..]];
        // Exactly the entry access plus SETSELFDELEGATE_WRITE_GAS, so a short state budget cannot spill into execution gas.
        TxFrame setDelegate = refusal == SetDelegateRefusal.StateGasShort
            ? new(FrameMode.Sender, FrameFlags.None, target: null, Eip8038Constants.WarmAccess + Eip7851Constants.SetSelfDelegateWriteGas,
                (ulong)GasCostOf.PerAuthBaseState - 1, UInt256.Zero, data)
            : Frame(FrameMode.Sender, FrameFlags.AtomicBatch, data: data);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(SelfSignedFrameTx(setDelegate, Frame(FrameMode.Sender, target: reverter)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            if (frameGasUsed is not null)
            {
                Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure), "set-delegate frame status");
                Assert.That(tracer.FrameReceipts![2].GasUsed, Is.EqualTo(frameGasUsed), "set-delegate frame gas");
            }
            else
            {
                // The write did run, and only the failing partner unrolled it.
                Assert.That(tracer.FrameReceipts![2].ExecutionGasUsed, Is.EqualTo(Eip8038Constants.WarmAccess + Eip7851Constants.SetSelfDelegateWriteGas), "set-delegate frame execution gas");
                Assert.That(tracer.FrameReceipts![3].Status, Is.EqualTo(TxFrameReceipt.StatusFailure), "batch partner status");
            }
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.Empty, "sender code");
        }
    }

    // SETSELFDELEGATE_WRITE_GAS and the new indicator's EIP-8037 state gas on top of the frame's entry access, plus the
    // sender's account when it does not exist yet, which only a sponsor approving payment later allows.
    [Test]
    public void Execute_SetDelegateFromCodelessSender_ChargesSetSelfDelegateAndStateGas([Values] bool senderExists)
    {
        UseBogotaWithFrames(eip7851: true);
        DeployContract(SetDelegateTarget, Prepare.EvmCode.STOP().Done);
        Address sponsor = TestItem.AddressD;
        DeployContract(sponsor, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);
        if (senderExists) DeployContract(Sender, [], 1);

        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Secp256k1Proof(Sender),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            Frame(FrameMode.Sender, data: SetDelegateData(SetDelegateTarget), stateGasLimit: (ulong)(GasCostOf.PerAuthBaseState + GasCostOf.NewAccountState)),
            new TxFrame(FrameMode.Default, FrameFlags.ApprovePayment, sponsor, executionGasLimit: 200_000, (ulong)GasCostOf.NewAccountState, UInt256.Zero, default));
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![2].ExecutionGasUsed, Is.EqualTo(Eip8038Constants.WarmAccess + Eip7851Constants.SetSelfDelegateWriteGas), "execution gas");
            Assert.That(tracer.FrameReceipts[2].StateGasUsed,
                Is.EqualTo((ulong)(GasCostOf.PerAuthBaseState + (senderExists ? 0 : GasCostOf.NewAccountState))), "state gas");
            Assert.That(tracer.FrameReceipts[3].StateGasUsed, Is.Zero, "payment approval creates no account");
            Assert.That(_stateProvider.GetCode(Sender).Length, Is.EqualTo(Eip7702Constants.DelegationHeaderLength + Address.Size), "sender code");
        }
    }

    // The exception to EIP-7851's empty-code halt is a SENDER frame whose resolved target is tx.sender, nothing else.
    [TestCase(FrameMode.Sender, true, true)]
    [TestCase(FrameMode.Sender, false, false)]
    [TestCase(FrameMode.Default, true, false)]
    public void Execute_SetDelegateData_DelegatesOnlyInASenderFrameToTheSender(FrameMode mode, bool targetsSender, bool delegates)
    {
        UseBogotaWithFrames(eip7851: true);
        SetUpCodelessSenderAndMarkingDelegate();
        // The other target signs the transaction too, so only the target rule keeps its frame from delegating it.
        PrivateKey codelessKey = TestItem.PrivateKeyD;
        Address codeless = codelessKey.Address;
        DeployContract(codeless, [], 1);

        TransactionResult result = Process(SelfSignedFrameTx(codelessKey, Frame(mode, target: targetsSender ? null : codeless, data: SetDelegateData(SetDelegateTarget))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetCode(Sender).Length, Is.EqualTo(delegates ? Eip7702Constants.DelegationHeaderLength + Address.Size : 0), "sender code");
            Assert.That(_stateProvider.GetCode(codeless).ToArray(), Is.Empty, "other account's code");
        }
    }

    private static byte[] DefaultAccountDelegation(bool ecdsaDisabled) =>
        [.. ecdsaDisabled ? Eip7851Constants.DelegationHeader : Eip7702Constants.DelegationHeader, .. Eip8141Constants.DefaultAccountAddress.Bytes];

    private static Transaction SelfSignedFrameTx(ulong nonce, params TxFrame[] frames) =>
        ProvedFrameTx(nonce, TestItem.PrivateKeyA, [SelfVerifyFrame(), .. frames]);

    [Test]
    public void Execute_CodelessSenderOnTheDefaultCode_ApprovesWithItsEcdsaKey()
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender([]);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(SelfSignedFrameTx(Frame(FrameMode.Sender, target: Recipient, value: 5)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetCodeHash(Eip8141Constants.DefaultAccountAddress), Is.EqualTo(Keccak.OfAnEmptyString));
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((UInt256)5));
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1UL));
            Assert.That(tracer.FrameReceipts![1].GasUsed, Is.EqualTo(Eip8038Constants.WarmAccess), "verify frame gas");
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.Empty, "sender code");
        }
    }

    [Test]
    public void Execute_SenderDelegatedToDefaultAccount_IsNotApprovedByAnEcdsaProof([Values] bool ecdsaDisabled)
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender(DefaultAccountDelegation(ecdsaDisabled));

        TransactionResult result = Process(SelfSignedFrameTx(Frame(FrameMode.Sender, target: Recipient, value: 5)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain(ecdsaDisabled ? "VERIFY frame reverted" : "SENDER frame before execution approval"));
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(UInt256.Zero));
            Assert.That(_stateProvider.GetNonce(Sender), Is.Zero);
        }
    }

    [Test]
    public void Execute_ProofFrameOnTheDefaultAccount_InvalidatesTheTransaction([Values] bool targetsDefaultAccount)
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender(DefaultAccountDelegation(ecdsaDisabled: true));
        Address verifier = targetsDefaultAccount ? Eip8141Constants.DefaultAccountAddress : Sender;

        TransactionResult result = Process(ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA,
            FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], 100_000), SelfVerifyFrame()));

        Assert.That(result.TransactionExecuted, Is.False);
        AssertProofClaimDoesNotHold(result);
    }

    [Test]
    public void Execute_SenderDelegatedToACodelessAddress_IsNotApproved()
    {
        UseBogotaWithFrames(eip7851: true);
        DeployContract(Sender, Eip7851Constants.CreateEcdsaDisabledDelegation(TestItem.AddressD), 1.Ether);

        TransactionResult result = Process(SelfSignedFrameTx(Frame(FrameMode.Sender, target: Recipient, value: 5)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("SENDER frame before execution approval"));
        }
    }

    [Test]
    public void Execute_DelegatedDefaultAccount_ApprovesTheScopeItsFrameAllows([Values] bool splitScopes, [Values] bool noScope)
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        TxFrame[] verifyFrames = splitScopes
            ? [KeyedVerifyFrame(key, flags: noScope ? FrameFlags.None : FrameFlags.ApproveExecution), KeyedVerifyFrame(key, flags: FrameFlags.ApprovePayment)]
            : [KeyedVerifyFrame(key, flags: noScope ? FrameFlags.None : FrameFlags.ApproveExecutionAndPayment)];

        TransactionResult result = Process(FrameTx(nonce: 0, [KeyProof(key), .. verifyFrames, Frame(FrameMode.Sender, target: Recipient, value: 5)]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(!noScope), result.ErrorDescription);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(noScope ? UInt256.Zero : (UInt256)5));
        }
    }

    public enum DefaultCodeSetDelegateCase
    {
        Valid,
        TrailingByte,
        SelectorOnly,
        ZeroDelegate,
    }

    [Test]
    public void Execute_DefaultAccountSetDelegate_DecidesAsTheNativeOperation([Values] DefaultCodeSetDelegateCase setDelegateCase)
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender([]);
        byte[] codeBefore = _stateProvider.GetCode(Sender).ToArray();
        byte[] data = setDelegateCase switch
        {
            DefaultCodeSetDelegateCase.TrailingByte => [.. SetDelegateData(SetDelegateTarget), 0],
            DefaultCodeSetDelegateCase.SelectorOnly => SetDelegateData(SetDelegateTarget)[..1],
            DefaultCodeSetDelegateCase.ZeroDelegate => SetDelegateData(Address.Zero),
            _ => SetDelegateData(SetDelegateTarget),
        };
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(SelfSignedFrameTx(Frame(FrameMode.Sender, data: data)), tracer: tracer);

        bool valid = setDelegateCase == DefaultCodeSetDelegateCase.Valid;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(valid ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure));
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.EqualTo(valid ? Eip7851Constants.CreateEcdsaDisabledDelegation(SetDelegateTarget) : codeBefore));
        }
    }

    [Test]
    public void Execute_SetDelegateToDefaultAccount_Reverts()
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender([]);
        byte[] codeBefore = _stateProvider.GetCode(Sender).ToArray();
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(SelfSignedFrameTx(Frame(FrameMode.Sender, data: SetDelegateData(Eip8141Constants.DefaultAccountAddress))), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.EqualTo(codeBefore), "sender code");
        }
    }

    private static readonly Address KeyVerifier = TestItem.AddressD;

    private static readonly Address SignatureChecker = new("0x0000000000000000000000000000000000c11271");

    private static byte[] AccountKey(int length, byte fill = 0x5a)
    {
        byte[] key = new byte[length];
        key.AsSpan().Fill(fill);
        key[^1] = (byte)length;
        return key;
    }

    private static TxFrame KeyProof(byte[] key, int msgLength = 32) =>
        FrameTxTestFrames.Proof(KeyVerifier, key, new byte[msgLength], [1], 50_000);

    private static TxFrame CallProof(byte[] key, Address account, byte[] data)
    {
        byte[] msg40 = new byte[FrameTxSigHash.WideLength];
        Eip8141DefaultCode.ComputeCallMessage(account, data, msg40);
        return FrameTxTestFrames.Proof(KeyVerifier, key, msg40[..32], [1], 50_000);
    }

    private static TxFrame KeyedVerifyFrame(byte[] name, ulong gasLimit = 200_000, FrameFlags flags = FrameFlags.ApproveExecutionAndPayment) =>
        new(FrameMode.Verify, flags, target: null, gasLimit, UInt256.Zero, name);

    private static UInt256 KeystoreRow(Address verifier, byte config = 0)
    {
        byte[] row = new byte[32];
        row[0] = config;
        verifier.Bytes.CopyTo(row.AsSpan(Eip8141Constants.KeystoreRowConfigLength));
        return new UInt256(row, isBigEndian: true);
    }

    private static StorageCell KeystoreRowCell(Address account, byte[] key) =>
        new(Eip8141Constants.KeystoreAddress, Eip8141DefaultCode.KeystoreRowSlot(account, key));

    private void WriteKeystoreRow(Address account, byte[] key, in UInt256 row)
    {
        if (!_stateProvider.AccountExists(Eip8141Constants.KeystoreAddress)) DeployContract(Eip8141Constants.KeystoreAddress, Prepare.EvmCode.Op(Instruction.STOP).Done);
        _stateProvider.Set(KeystoreRowCell(account, key), row);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
    }

    private void SetUpKeyedSender(byte[] key, Address? verifier = null)
    {
        DeployContract(KeyVerifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Sender, DefaultAccountDelegation(ecdsaDisabled: true), 1.Ether);
        WriteKeystoreRow(Sender, key, KeystoreRow(verifier ?? KeyVerifier));
    }

    [Test]
    public void KeystoreRowSlot_HashesTheKeyIdUnderTheAccount([Values(32, 40, 64)] int keyLength)
    {
        byte[] key = AccountKey(keyLength);
        byte[] id = keyLength == 32 ? key : Keccak.Compute(key).BytesToArray();
        byte[] rows = Keccak.Compute([.. id, .. new byte[31], 2]).BytesToArray();
        byte[] slot = Keccak.Compute([.. new byte[12], .. Sender.Bytes, .. rows]).BytesToArray();

        Assert.That(Eip8141DefaultCode.KeystoreRowSlot(Sender, key), Is.EqualTo(new UInt256(slot, isBigEndian: true)));
    }

    [Test]
    public void ComputeCallMessage_IsTheShake256OfTheErc191PrefixTheAccountAndTheData([Values(3, 234, 235, 1000)] int length)
    {
        byte[] data = new byte[length];
        data.AsSpan().Fill(1);
        byte[] expected = new byte[FrameTxSigHash.WideLength];
        KeccakHash.ComputeShake256([0x19, 0x00, .. Sender.Bytes, .. data], expected);
        byte[] msg40 = new byte[FrameTxSigHash.WideLength];

        Eip8141DefaultCode.ComputeCallMessage(Sender, data, msg40);

        Assert.That(msg40, Is.EqualTo(expected));
    }

    [TestCase(32, 32)]
    [TestCase(32, 40)]
    [TestCase(40, 40)]
    [TestCase(64, 32)]
    public void Execute_KeyedAccount_ApprovesOnAProofOfTheKeyItsVerifyFrameNames(int keyLength, int msgLength)
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(keyLength);
        SetUpKeyedSender(key);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(FrameTx(nonce: 0, KeyProof(key, msgLength), KeyedVerifyFrame(key), Frame(FrameMode.Sender, target: Recipient, value: 5)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((UInt256)5));
            Assert.That(tracer.FrameReceipts![1].ExecutionGasUsed, Is.EqualTo(Eip8038Constants.WarmAccess + Eip8038Constants.ColdAccountAccess + Eip8038Constants.ColdStorageAccess), "verify frame gas");
        }
    }

    public enum KeyedAccountRefusal
    {
        OtherKey,
        OtherVerifier,
        EcdsaProof,
        KeyTooShort,
        KeyTooLong,
        NoRow,
        NonZeroConfig,
        NoName,
    }

    [Test]
    public void Execute_KeyedAccount_IsNotApprovedWithoutAProofOfAFullRow([Values] KeyedAccountRefusal refusal)
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = refusal switch
        {
            KeyedAccountRefusal.KeyTooShort => AccountKey(31),
            KeyedAccountRefusal.KeyTooLong => AccountKey(65),
            _ => AccountKey(40),
        };
        Address otherVerifier = TestItem.AddressE;
        DeployContract(otherVerifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        SetUpKeyedSender(key, refusal == KeyedAccountRefusal.OtherVerifier ? otherVerifier : null);
        if (refusal is KeyedAccountRefusal.NoRow or KeyedAccountRefusal.NonZeroConfig)
        {
            WriteKeystoreRow(Sender, key, refusal == KeyedAccountRefusal.NoRow ? UInt256.Zero : KeystoreRow(KeyVerifier, config: 1));
        }

        Transaction tx = refusal switch
        {
            KeyedAccountRefusal.OtherKey => FrameTx(nonce: 0, KeyProof(AccountKey(40, fill: 0x5b)), KeyedVerifyFrame(key)),
            KeyedAccountRefusal.EcdsaProof => SelfSignedFrameTx(nonce: 0),
            KeyedAccountRefusal.NoName => FrameTx(nonce: 0, KeyProof(key), SelfVerifyFrame()),
            _ => FrameTx(nonce: 0, KeyProof(key), KeyedVerifyFrame(key)),
        };

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain(refusal == KeyedAccountRefusal.KeyTooLong ? "key and msg lengths are 32 to 64" : "VERIFY frame reverted"));
            Assert.That(_stateProvider.GetNonce(Sender), Is.Zero);
        }
    }

    [Test]
    public void Execute_KeyedAccountVerifyFrameShortOfTheRowRead_InvalidatesTheTransaction()
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(44);
        SetUpKeyedSender(key);

        TransactionResult result = Process(FrameTx(nonce: 0, KeyProof(key),
            KeyedVerifyFrame(key, Eip8038Constants.WarmAccess + Eip8038Constants.ColdAccountAccess + Eip8038Constants.ColdStorageAccess - 1)));

        Assert.That(result.TransactionExecuted, Is.False);
    }

    [Test]
    public void Execute_SetDelegateToTheDefaultAccountWithAProvenRow_MakesItAKeyedAccount([Values(32, 40, 44, 64)] int keyLength)
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender([]);
        DeployContract(KeyVerifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        byte[] key = AccountKey(keyLength);
        WriteKeystoreRow(Sender, key, KeystoreRow(KeyVerifier));
        FrameReceiptTracer tracer = new();

        TransactionResult setDelegate = Process(ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA, KeyProof(key, msgLength: 40), SelfVerifyFrame(),
            Frame(FrameMode.Sender, data: SetDelegateData(Eip8141Constants.DefaultAccountAddress, key))), tracer: tracer);
        byte[] codeAfter = _stateProvider.GetCode(Sender).ToArray();
        TransactionResult ecdsa = Process(SelfSignedFrameTx(nonce: 1, Frame(FrameMode.Sender, target: Recipient, value: 5)));
        TransactionResult keyed = Process(FrameTx(nonce: 1, KeyProof(key), KeyedVerifyFrame(key), Frame(FrameMode.Sender, target: Recipient, value: 5)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setDelegate.TransactionExecuted, Is.True, setDelegate.ErrorDescription);
            Assert.That(tracer.FrameReceipts![3].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[3].ExecutionGasUsed, Is.EqualTo(Eip8038Constants.WarmAccess + Eip8038Constants.ColdAccountAccess + Eip8038Constants.ColdStorageAccess + Eip7851Constants.SetSelfDelegateWriteGas), "entry, row read and write");
            Assert.That(codeAfter, Is.EqualTo(DefaultAccountDelegation(ecdsaDisabled: true)), "sender code");
            Assert.That(ecdsa.TransactionExecuted, Is.False, "the ECDSA key is off");
            Assert.That(keyed.TransactionExecuted, Is.True, keyed.ErrorDescription);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((UInt256)5));
        }
    }

    public enum SetDelegateNameRefusal
    {
        NoRow,
        NonZeroConfig,
        RowKeyNotProven,
        NoName,
        NameForAnotherDelegate,
        EcdsaKeyNotProven,
    }

    [Test]
    public void Execute_SetDelegateWithANameRefused_RevertsAndLeavesTheAccount([Values] SetDelegateNameRefusal refusal)
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender([]);
        DeployContract(KeyVerifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        byte[] key = AccountKey(40);
        WriteKeystoreRow(Sender, key, refusal switch
        {
            SetDelegateNameRefusal.NoRow => UInt256.Zero,
            SetDelegateNameRefusal.NonZeroConfig => KeystoreRow(KeyVerifier, config: 1),
            _ => KeystoreRow(KeyVerifier),
        });
        byte[] data = refusal switch
        {
            SetDelegateNameRefusal.NoName => SetDelegateData(Eip8141Constants.DefaultAccountAddress),
            SetDelegateNameRefusal.NameForAnotherDelegate => SetDelegateData(SetDelegateTarget, key),
            _ => SetDelegateData(Eip8141Constants.DefaultAccountAddress, key),
        };
        TxFrame[] proofs = refusal == SetDelegateNameRefusal.RowKeyNotProven ? [] : [KeyProof(key)];
        Address sponsor = TestItem.PrivateKeyC.Address;
        _stateProvider.CreateAccount(sponsor, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        Transaction tx = refusal == SetDelegateNameRefusal.EcdsaKeyNotProven
            ? FrameTx(nonce: 0, [FrameTxTestFrames.Secp256k1Proof(sponsor), .. proofs, DefaultCodeVerifyFrame(FrameFlags.ApprovePayment, sponsor), Frame(FrameMode.Sender, data: data)])
            : ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA, [.. proofs, SelfVerifyFrame(), Frame(FrameMode.Sender, data: data)]);
        if (refusal == SetDelegateNameRefusal.EcdsaKeyNotProven) FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyC);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        if (refusal == SetDelegateNameRefusal.EcdsaKeyNotProven)
        {
            Assert.That(result.TransactionExecuted, Is.False, "a SENDER frame needs the sender's approval");
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.Empty, "sender code");
        }
    }

    [Test]
    public void Execute_SetDelegateToTheDefaultAccountRevertedWithItsBatch_UndoesTheIndicator()
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender([]);
        DeployContract(KeyVerifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        byte[] key = AccountKey(44);
        WriteKeystoreRow(Sender, key, KeystoreRow(KeyVerifier));
        TxFrame setDelegate = new(FrameMode.Sender, FrameFlags.AtomicBatch, target: null, executionGasLimit: 200_000, DefaultFrameStateGasLimit, UInt256.Zero,
            SetDelegateData(Eip8141Constants.DefaultAccountAddress, key));

        TransactionResult result = Process(ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA, KeyProof(key), SelfVerifyFrame(), setDelegate, Frame(FrameMode.Sender, target: Observer)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.Empty, "sender code");
        }
    }

    [Test]
    public void Execute_KeyedAccountSetDelegate_ProvesTheKeyItNames()
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(FrameTx(nonce: 0, KeyProof(key), KeyedVerifyFrame(key), Frame(FrameMode.Sender, data: SetDelegateData(SetDelegateTarget, key))), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.EqualTo(Eip7851Constants.CreateEcdsaDisabledDelegation(SetDelegateTarget)));
            Assert.That(tracer.FrameReceipts[^1].ExecutionGasUsed, Is.EqualTo(3 * Eip8038Constants.WarmAccess + Eip7851Constants.SetSelfDelegateWriteGas), "entry and the warm row read");
            Assert.That(StorageAt(KeystoreRowCell(Sender, key)), Is.EqualTo(KeystoreRow(KeyVerifier)), "set-delegate keeps the row");
        }
    }

    [Test]
    public void Execute_KeyedAccountSetDelegate_RevertsWithoutAProvenNameOrToTheDefaultAccount([Values] bool toDefaultAccount)
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        FrameReceiptTracer tracer = new();
        byte[] data = toDefaultAccount ? SetDelegateData(Eip8141Constants.DefaultAccountAddress, key) : SetDelegateData(SetDelegateTarget);

        TransactionResult result = Process(FrameTx(nonce: 0, KeyProof(key), KeyedVerifyFrame(key), Frame(FrameMode.Sender, data: data)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.EqualTo(DefaultAccountDelegation(ecdsaDisabled: true)));
        }
    }

    private static byte[] IsValidSignatureData(byte[] hash, byte[] signature, int offset = 64)
    {
        byte[] data = new byte[4 + 32 + 32 + 32 + (signature.Length + 31) / 32 * 32];
        BinaryPrimitives.WriteUInt32BigEndian(data, Eip8141Constants.Erc1271Selector);
        hash.CopyTo(data, 4);
        data[4 + 32 + 31] = (byte)offset;
        data[4 + 64 + 31] = (byte)signature.Length;
        signature.CopyTo(data, 4 + 96);
        return data;
    }

    private static byte[] VouchData(byte[] vouchKey, UInt256 value, byte[] name) =>
        [Eip8141Constants.VouchSelector, .. vouchKey, .. value.ToBigEndian(), .. name];

    /// <summary>Code that calls <paramref name="target"/> with <paramref name="input"/>, storing whether the call succeeded at slot 1
    /// and the first word of its output at slot 0.</summary>
    private static byte[] CallAndStoreCode(Address target, byte[] input, bool isStatic = false)
    {
        int outputOffset = (input.Length + 31) / 32 * 32;
        Prepare code = Prepare.EvmCode.StoreDataInMemory(0, input).PushData(32).PushData(outputOffset).PushData(input.Length).PushData(0);
        if (!isStatic) code.PushData(0);
        return code.PushData(target).PushData(100_000).Op(isStatic ? Instruction.STATICCALL : Instruction.CALL)
            .PushData(1).Op(Instruction.SSTORE)
            .PushData(outputOffset).Op(Instruction.MLOAD).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done;
    }

    [Test]
    public void Execute_FrameAndCallToDefaultAccountDelegation_RunDefaultCodeOnlyWhenEcdsaDisabled([Values] bool ecdsaDisabled, [Values] bool isStatic)
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, DefaultAccountDelegation(ecdsaDisabled));
        byte[] data = IsValidSignatureData(TestItem.KeccakA.BytesToArray(), AccountKey(40));
        DeployContract(SignatureChecker, CallAndStoreCode(Observer, data, isStatic));
        (EthereumTransactionProcessor processor, TracedAccessWorldState state) = TracedProcessor();
        FrameReceiptTracer tracer = new();
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer, data: data), Frame(FrameMode.Sender, target: SignatureChecker));

        Assert.That(Process(processor, tx, tracer: tracer).TransactionExecuted, Is.True);

        ulong frameGas = 2 * Eip8038Constants.ColdAccountAccess + (ecdsaDisabled ? Eip8141Constants.CallClaimGas + Eip8038Constants.ColdStorageAccess : 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[1].ExecutionGasUsed, Is.EqualTo(frameGas));
            Assert.That(StorageAt(new StorageCell(SignatureChecker, 1)), Is.EqualTo(UInt256.One), "call succeeded");
            Assert.That(StorageAt(new StorageCell(SignatureChecker, 0)), Is.EqualTo(ecdsaDisabled ? new UInt256(Eip8141DefaultCode.Erc1271Output(false), isBigEndian: true) : UInt256.Zero));
            Assert.That(state.GetGeneratingBlockAccessList()!.GetAccountChanges(Eip8141Constants.KeystoreAddress), ecdsaDisabled ? Is.Not.Null : Is.Null);
        }
    }

    [TestCase(12345, true, false, false)]
    [TestCase(0, true, false, false)]
    [TestCase(12345, false, false, false)]
    [TestCase(12345, true, true, false)]
    [TestCase(12345, true, false, true)]
    public void Execute_DefaultCallFrame_LogsValueTransferOnlyUnderEip7708(int amount, bool eip7708, bool reverts, bool self)
    {
        UseBogotaWithFrames(eip7851: true);
        _spec.IsEip7708Enabled = eip7708;
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        Address target = self ? Sender : Recipient;
        if (!self) DeployContract(target, DefaultAccountDelegation(ecdsaDisabled: true));
        UInt256 value = (UInt256)amount;
        byte[] data = reverts ? VouchData(TestItem.KeccakA.BytesToArray(), UInt256.One, key) : IsValidSignatureData(TestItem.KeccakA.BytesToArray(), key);
        Transaction tx = FrameTx(nonce: 0, KeyProof(key), KeyedVerifyFrame(key), Frame(FrameMode.Sender, target: target, value: value, data: data));

        TxReceipt receipt = ProcessThroughReceiptsTracer(tx, static _ => NullBlockTracer.Instance);

        Assert.That(receipt.FrameReceipts, Is.Not.Null);
        TxFrameReceipt frame = receipt.FrameReceipts[^1];
        LogEntry[] expected = eip7708 && !value.IsZero && !self && !reverts ? [TransferLog.CreateTransfer(Sender, target, in value)] : [];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Status, Is.EqualTo(reverts ? TxFrameReceipt.StatusFailure : TxFrameReceipt.StatusSuccess));
            if (!self) Assert.That(_stateProvider.GetBalance(target), Is.EqualTo(reverts ? UInt256.Zero : value));
            Assert.That(frame.Logs, Is.EqualTo(expected).UsingPropertiesComparer());
            Assert.That(receipt.Logs, Is.EqualTo(frame.Logs));
        }
    }

    private Address DeployTcreateSender(int preFund, int endowment)
    {
        byte[] init = Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        byte[] salt = new byte[32];
        Address sender = ContractAddress.FromTransientCreate(Recipient, salt, init);
        if (preFund != 0) _stateProvider.CreateAccount(sender, (UInt256)preFund);
        DeployContract(Recipient, Prepare.EvmCode.TCreate(init, salt, (UInt256)endowment).Op(Instruction.POP).Done, 10);
        return sender;
    }

    private static class FrameAccess<TGasPolicy> where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        [UnsafeAccessor(UnsafeAccessorKind.Method)]
        internal static extern TransactionSubstate ExecuteFrame<TTracing>(TransactionProcessorBase<TGasPolicy> processor, TxFrame frame,
            Address resolvedTarget, Address caller, FrameTxContext frameContext, in StackAccessTracker accessTracker, IReleaseSpec spec,
            ITxTracer tracer, out ulong gasUsed, out long stateGasUsed) where TTracing : struct, IFlag;
    }

    [Test]
    public void Execute_DefaultCallFrame_AfterTcreate_ReturnsErc1271Answer([Values] bool fromTcreate)
    {
        UseBogotaWithFrames(eip8360: true, eip7851: true);
        Address created = DeployTcreateSender(5, 0);
        Address sender = fromTcreate ? created : Sender;
        if (!fromTcreate) DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, DefaultAccountDelegation(ecdsaDisabled: true));
        byte[] data = IsValidSignatureData(TestItem.KeccakA.BytesToArray(), AccountKey(40));
        TxFrame[] frames = [Frame(FrameMode.Default, target: Recipient), SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer, value: 1, data: data)];
        Transaction tx = FrameTx(0, frames);
        tx.SenderAddress = sender;
        tx.GasPrice = 0;
        FrameTxContext context = new(sender, 0, frames, tx, null, default, default, default);
        EthereumCodeInfoRepository repository = new(_stateProvider);
        EthereumVirtualMachine vm = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        EthereumTransactionProcessor processor = new(BlobBaseFeeCalculator.Instance, _specProvider, _stateProvider, vm, repository, LimboLogs.Instance);
        processor.SetBlockExecutionContext(new BlockExecutionContext(Build.A.BlockHeader.TestObject, Spec));
        using StackAccessTracker tracker = new();
        for (int i = 0; i < frames.Length; i++)
        {
            context.CurrentFrameIndex = i;
            Address caller = frames[i].Mode == FrameMode.Sender ? sender : Eip8141Constants.EntryPointAddress;
            vm.SetTxExecutionContext(new TxExecutionContext(caller, repository, null, default, context));
            TransactionSubstate result = FrameAccess<EthereumGasPolicy>.ExecuteFrame<OffFlag>(processor, frames[i], context.ResolvedTarget(i), caller,
                context, in tracker, Spec, NullTxTracer.Instance, out ulong gas, out long stateGas);
            Assert.That(result.EvmExceptionType, Is.EqualTo(EvmExceptionType.None));
            if (i != frames.Length - 1) continue;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracker.IsTransientCreate(_stateProvider, created, out _), Is.True);
                Assert.That(context.SenderApproved, Is.True);
                Assert.That(result.Output.ToArray(), Is.EqualTo(Eip8141DefaultCode.Erc1271Output(false)));
                Assert.That(gas, Is.EqualTo(2 * Eip8038Constants.ColdAccountAccess + Eip8141Constants.CallClaimGas + Eip8038Constants.ColdStorageAccess
                    + (fromTcreate ? Eip8038Constants.AccountWrite : 0)));
                Assert.That(stateGas, Is.Zero);
                Assert.That(_stateProvider.GetBalance(Observer), Is.EqualTo(UInt256.One));
            }
        }
    }

    public enum TcreateTransfer { Charge, Refund, OutOfGas, Revert, Halt }

    [Test]
    public void Execute_DefaultCallFrame_AfterTcreate_SettlesTransfer([Values] TcreateTransfer transfer)
    {
        UseDefaultVouch();
        _spec.IsEip8360Enabled = true;
        bool drains = transfer is TcreateTransfer.Revert or TcreateTransfer.Halt;
        bool succeeds = transfer is TcreateTransfer.Charge or TcreateTransfer.Refund;
        int preFund = drains ? 0 : 5;
        int endowment = transfer == TcreateTransfer.Refund || drains ? 1 : 0;
        Address sender = DeployTcreateSender(preFund, endowment);
        byte[] key = AccountKey(40);
        byte[] input = Eip8151Tests.CreateInput(TestItem.PrivateKeyA);
        byte[] data = VouchData(Keccak.Compute(input).BytesToArray(), UInt256.One, key);
        DeployContract(KeyVerifier, [(byte)Instruction.STOP]);
        DeployContract(Sender, DefaultAccountDelegation(ecdsaDisabled: true));
        WriteKeystoreRow(Sender, key, KeystoreRow(KeyVerifier));
        DeployContract(Observer, CallAndStoreCode(ECRecoverPrecompile.Address, input, isStatic: true));
        ulong limit = transfer switch
        {
            TcreateTransfer.OutOfGas => Eip8038Constants.ColdAccountAccess + Eip8038Constants.AccountWrite - 1,
            TcreateTransfer.Halt => Eip8038Constants.ColdAccountAccess + Eip8141Constants.CallClaimGas - 1,
            _ => 200_000,
        };
        TxFrame proof = CallProof(key, Sender, data[..Eip8141Constants.VouchDataLength]);
        if (transfer == TcreateTransfer.Revert) data[1] ^= 1;
        Transaction BuildTx(byte[] callData)
        {
            Transaction tx = FrameTx(0, proof, Frame(FrameMode.Default, target: Recipient), SelfVerifyFrame(),
                new TxFrame(FrameMode.Sender, 0, Sender, limit, DefaultFrameStateGasLimit, UInt256.One, callData), Frame(FrameMode.Sender, target: Observer));
            tx.SenderAddress = sender;
            tx.GasPrice = 0;
            return tx;
        }

        FrameReceiptTracer ordinary = new();
        if (!drains) Assert.That(CallAndRestore(BuildTx([]), ordinary).TransactionExecuted, Is.True);
        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(BuildTx(data), tracer: tracer);
        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        TxFrameReceipt frame = tracer.FrameReceipts![3];
        ulong claim = Eip8141Constants.CallClaimGas + Eip8038Constants.ColdAccountAccess + Eip8038Constants.ColdStorageAccess;
        ulong expectedGas = transfer switch
        {
            TcreateTransfer.Halt or TcreateTransfer.OutOfGas => limit,
            TcreateTransfer.Revert => Eip8038Constants.ColdAccountAccess + claim,
            _ => ordinary.FrameReceipts![3].ExecutionGasUsed + claim + Eip8141Constants.VouchGas,
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.Status, Is.EqualTo(succeeds ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure));
            Assert.That(frame.ExecutionGasUsed, Is.EqualTo(expectedGas));
            Assert.That(frame.StateGasUsed, Is.Zero);
            Assert.That(tracer.MaxUsedGas - tracer.GasSpent, Is.EqualTo(transfer == TcreateTransfer.Refund ? Eip8038Constants.AccountWrite : 0));
            Assert.That(_stateProvider.GetBalance(sender), Is.EqualTo((UInt256)(preFund + endowment - (succeeds ? 1 : 0))));
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo(succeeds ? UInt256.One : UInt256.Zero));
            AssertStorage(Observer, 0, AddressAsWord(succeeds ? Sender : Address.Zero));
        }
    }

    public enum Erc1271Case
    {
        Proven,
        NotProven,
        ProvenForAnotherHash,
        OffsetNotSixtyFour,
        SignatureCut,
    }

    [Test]
    public void Execute_IsValidSignatureOfAKeyedAccount_AnswersOnAProofOfTheCallMessage([Values] Erc1271Case erc1271Case)
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        byte[] hash = Keccak.Compute("permit"u8).BytesToArray();
        byte[] data = IsValidSignatureData(hash, key, erc1271Case == Erc1271Case.OffsetNotSixtyFour ? 96 : 64);
        if (erc1271Case == Erc1271Case.SignatureCut) data = data[..(4 + 96 + key.Length - 1)];
        DeployContract(SignatureChecker, CallAndStoreCode(Sender, data));
        TxFrame[] proofs = erc1271Case switch
        {
            Erc1271Case.NotProven => [KeyProof(key)],
            Erc1271Case.ProvenForAnotherHash => [KeyProof(key), CallProof(key, Sender, Keccak.Compute("other"u8).BytesToArray())],
            _ => [KeyProof(key), CallProof(key, Sender, hash)],
        };

        TransactionResult result = Process(FrameTx(nonce: 0, [.. proofs, KeyedVerifyFrame(key), Frame(FrameMode.Sender, target: SignatureChecker)]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(StorageAt(new StorageCell(SignatureChecker, 1)), Is.EqualTo(UInt256.One), "call succeeded");
            Assert.That(StorageAt(new StorageCell(SignatureChecker, 0)),
                Is.EqualTo(new UInt256(Eip8141DefaultCode.Erc1271Output(erc1271Case == Erc1271Case.Proven), isBigEndian: true)));
        }
    }

    [Test]
    public void Execute_TracedCallToTheDefaultCode_ReportsTheCallAndItsGas()
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        byte[] hash = Keccak.Compute("permit"u8).BytesToArray();
        DeployContract(SignatureChecker, CallAndStoreCode(Sender, IsValidSignatureData(hash, key)));
        Transaction tx = FrameTx(nonce: 0, [KeyProof(key), CallProof(key, Sender, hash), KeyedVerifyFrame(key), Frame(FrameMode.Sender, target: SignatureChecker)]);
        GethLikeTxMemoryTracer opcodeTracer = new(tx, GethTraceOptions.Default);
        NativeCallTracer callTracer = new(tx, Spec, GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer });
        using CompositeTxTracer tracer = new(opcodeTracer, callTracer);

        Assert.That(ProcessTraced(tx, tracer).TransactionExecuted, Is.True);

        using GethLikeTxTrace opcodeTrace = opcodeTracer.BuildResult();
        using GethLikeTxTrace callResult = callTracer.BuildResult();
        JsonDocument callTrace = JsonDocument.Parse(JsonSerializer.Serialize(callResult.CustomTracerResult?.Value, EthereumJsonSerializer.JsonOptions));
        List<GethTxTraceEntry> entries = [.. opcodeTrace.Entries];
        int call = entries.FindIndex(static entry => entry.Opcode == nameof(Instruction.CALL));
        JsonElement? defaultCodeCall = CallFromTo(callTrace.RootElement, SignatureChecker, Sender);
        using (callTrace)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call, Is.GreaterThanOrEqualTo(0));
            Assert.That(entries[call + 1].Depth, Is.EqualTo(entries[call].Depth));
            Assert.That(defaultCodeCall, Is.Not.Null);
            Assert.That(entries[call].GasCost, Is.GreaterThan(HexGas(defaultCodeCall!.Value, "gas")));
            Assert.That(entries[call + 1].Gas,
                Is.EqualTo(entries[call].Gas - entries[call].GasCost + HexGas(defaultCodeCall.Value, "gas") - HexGas(defaultCodeCall.Value, "gasUsed")));
        }
    }

    private static ulong HexGas(JsonElement call, string property) => Convert.ToUInt64(call.GetProperty(property).GetString(), 16);

    private static JsonElement? CallFromTo(JsonElement node, Address caller, Address callee)
    {
        if (!node.TryGetProperty("calls", out JsonElement calls)) return null;
        bool isCaller = node.TryGetProperty("to", out JsonElement to) && string.Equals(to.GetString(), caller.ToString(), StringComparison.OrdinalIgnoreCase);
        foreach (JsonElement child in calls.EnumerateArray())
        {
            if (isCaller && string.Equals(child.GetProperty("to").GetString(), callee.ToString(), StringComparison.OrdinalIgnoreCase)) return child;
            if (CallFromTo(child, caller, callee) is JsonElement nested) return nested;
        }

        return null;
    }

    [Test]
    public void Execute_IsValidSignatureOfAKeyedAccountOutsideAFrameTransaction_IsRejected()
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        byte[] hash = Keccak.Compute("permit"u8).BytesToArray();
        DeployContract(SignatureChecker, CallAndStoreCode(Sender, IsValidSignatureData(hash, key)));
        PrivateKey caller = TestItem.PrivateKeyC;
        _stateProvider.CreateAccount(caller.Address, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        Transaction tx = Build.A.Transaction.WithTo(SignatureChecker).WithGasLimit(300_000).WithMaxFeePerGas(1).WithType(TxType.EIP1559)
            .WithChainId(TestBlockchainIds.ChainId).SignedAndResolved(caller).TestObject;

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(StorageAt(new StorageCell(SignatureChecker, 0)), Is.EqualTo(new UInt256(Eip8141DefaultCode.Erc1271Output(false), isBigEndian: true)));
        }
    }

    public enum VouchCallCase
    {
        Proven,
        NotProven,
        Static,
        DataTooShort,
    }

    [Test]
    public void Execute_VouchCallToAKeyedAccount_SucceedsOnlyWithAProofOfTheCallMessage([Values] VouchCallCase vouchCase)
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        byte[] vouchKey = Keccak.Compute("ecrecover input"u8).BytesToArray();
        byte[] data = VouchData(vouchKey, UInt256.One, key);
        byte[] callData = vouchCase == VouchCallCase.DataTooShort ? data[..(Eip8141Constants.VouchDataLength - 1)] : data;
        DeployContract(SignatureChecker, CallAndStoreCode(Sender, callData, isStatic: vouchCase == VouchCallCase.Static));
        TxFrame[] proofs = vouchCase == VouchCallCase.NotProven
            ? [KeyProof(key)]
            : [KeyProof(key), CallProof(key, Sender, data[..Eip8141Constants.VouchDataLength])];

        TransactionResult result = Process(FrameTx(nonce: 0, [.. proofs, KeyedVerifyFrame(key), Frame(FrameMode.Sender, target: SignatureChecker)]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(StorageAt(new StorageCell(SignatureChecker, 1)), Is.EqualTo(vouchCase == VouchCallCase.Proven ? UInt256.One : UInt256.Zero), "call succeeded");
        }
    }

    [Test]
    public void Execute_SenderVouchOperation_SucceedsOnlyWithAProofOfTheNamedKey([Values] bool proven)
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        byte[] vouchKey = Keccak.Compute("ecrecover input"u8).BytesToArray();
        FrameReceiptTracer tracer = new();
        byte[] name = proven ? key : AccountKey(40, fill: 0x5b);

        TransactionResult result = Process(FrameTx(nonce: 0, KeyProof(key), KeyedVerifyFrame(key), Frame(FrameMode.Sender, data: VouchData(vouchKey, UInt256.One, name))), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(proven ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure));
        }
    }

    private void UseDefaultVouch()
    {
        UseBogotaWithFrames(eip7851: true);
        _spec.IsEip8151Enabled = true;
        _spec.IsEip8565Enabled = true;
    }

    public enum DefaultVouchCase
    {
        Missing,
        Sender,
        DefaultFrame,
        MessageCall,
        RevertedCall,
        Cleared,
        UnrolledBatch,
        ValueCallAfterTCreate,
    }

    [Test]
    public void Execute_DefaultCodeVouch_ServesEcRecoverInALaterFrame([Values] DefaultVouchCase vouchCase)
    {
        UseDefaultVouch();
        _spec.IsEip8360Enabled = vouchCase == DefaultVouchCase.ValueCallAfterTCreate;
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        byte[] input = Eip8151Tests.CreateInput(TestItem.PrivateKeyA);
        byte[] vouchKey = Keccak.Compute(input).BytesToArray();
        byte[] data = VouchData(vouchKey, UInt256.One, key);
        DeployContract(Observer, CallAndStoreCode(ECRecoverPrecompile.Address, input, isStatic: true));
        bool callsFromContract = vouchCase is DefaultVouchCase.MessageCall or DefaultVouchCase.RevertedCall or DefaultVouchCase.ValueCallAfterTCreate;
        TxFrame[] proofs = vouchCase == DefaultVouchCase.DefaultFrame || callsFromContract
            ? [KeyProof(key), CallProof(key, Sender, data[..Eip8141Constants.VouchDataLength])]
            : [KeyProof(key)];
        if (callsFromContract)
        {
            Prepare call = vouchCase == DefaultVouchCase.ValueCallAfterTCreate
                ? Prepare.EvmCode.TCreate(Prepare.EvmCode.ForInitOf([(byte)Instruction.PUSH0]).Done, new byte[32], 0).Op(Instruction.POP)
                    .StoreDataInMemory(0, data).PushData(0).PushData(0).PushData(data.Length).PushData(0).PushData(1).PushData(Sender).PushData(100_000).Op(Instruction.CALL).Op(Instruction.POP)
                : Prepare.EvmCode.CallWithInput(Sender, 100_000, data).Op(Instruction.POP);
            if (vouchCase == DefaultVouchCase.RevertedCall) call.Revert(0, 0);
            DeployContract(SignatureChecker, call.Done, vouchCase == DefaultVouchCase.ValueCallAfterTCreate ? UInt256.One : UInt256.Zero);
            DeployContract(Recipient, Prepare.EvmCode.Call(SignatureChecker, 150_000).Done);
        }
        if (vouchCase == DefaultVouchCase.UnrolledBatch) DeployContract(Recipient, RevertWithWord(0));
        TxFrame[] vouches = vouchCase switch
        {
            DefaultVouchCase.Missing => [],
            DefaultVouchCase.DefaultFrame => [Frame(FrameMode.Default, data: data)],
            DefaultVouchCase.MessageCall or DefaultVouchCase.RevertedCall or DefaultVouchCase.ValueCallAfterTCreate => [Frame(FrameMode.Sender, target: Recipient)],
            DefaultVouchCase.Cleared => [Frame(FrameMode.Sender, data: data), Frame(FrameMode.Sender, data: VouchData(vouchKey, UInt256.Zero, key))],
            DefaultVouchCase.UnrolledBatch => [Frame(FrameMode.Sender, FrameFlags.AtomicBatch, data: data), Frame(FrameMode.Sender, target: Recipient)],
            _ => [Frame(FrameMode.Sender, data: data)],
        };
        Transaction tx = FrameTx(nonce: 0, [.. proofs, KeyedVerifyFrame(key), .. vouches, Frame(FrameMode.Sender, target: Observer)]);

        bool vouched = vouchCase is DefaultVouchCase.Sender or DefaultVouchCase.DefaultFrame or DefaultVouchCase.MessageCall or DefaultVouchCase.ValueCallAfterTCreate;
        AssertEcRecoverResult(tx, vouched ? Sender : Address.Zero);
        if (vouched)
        {
            Transaction next = FrameTx(nonce: 1, KeyProof(key), KeyedVerifyFrame(key), Frame(FrameMode.Sender, target: Observer));
            AssertEcRecoverResult(next, Address.Zero);
        }
    }

    [Test]
    public void Execute_DefaultCallVouch_UsesThePaddedEcRecoverInput([Values(97, 160)] int length, [Values] bool sameInput)
    {
        UseDefaultVouch();
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        byte[] input = Eip8151Tests.CreateInputOfLength(length);
        byte[] padded = Eip8151Tests.CreatePaddedInput(input);
        Address recovered = Eip8151Tests.RecoveredAddress(padded);
        DeployContract(recovered, DefaultAccountDelegation(ecdsaDisabled: true));
        WriteKeystoreRow(recovered, key, KeystoreRow(KeyVerifier));
        if (!sameInput) padded[^1] ^= 1;
        byte[] data = VouchData(Keccak.Compute(padded).BytesToArray(), UInt256.One << 255, key);
        DeployContract(Observer, CallAndStoreCode(ECRecoverPrecompile.Address, input, isStatic: true));
        Transaction tx = FrameTx(nonce: 0, KeyProof(key), CallProof(key, recovered, data[..Eip8141Constants.VouchDataLength]), KeyedVerifyFrame(key),
            Frame(FrameMode.Sender, target: recovered, data: data), Frame(FrameMode.Sender, target: Observer));

        AssertEcRecoverResult(tx, sameInput ? recovered : Address.Zero);
    }

    private void AssertEcRecoverResult(Transaction tx, Address expected)
    {
        TransactionResult result = Process(tx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            AssertStorage(Observer, 1, UInt256.One, "ecRecover succeeded");
            AssertStorage(Observer, 0, AddressAsWord(expected));
        }
    }

    [Test]
    public void Execute_SenderOnDefaultAccountRedelegatesToAWallet_TheWalletApproves()
    {
        UseBogotaWithFrames(eip7851: true);
        byte[] key = AccountKey(40);
        SetUpKeyedSender(key);
        Address wallet = TestItem.AddressE;
        DeployContract(wallet, [.. ApproveCode(FrameFlags.ApproveExecutionAndPayment), (byte)Instruction.STOP]);
        FrameReceiptTracer tracer = new();

        TransactionResult toWallet = Process(FrameTx(nonce: 0, KeyProof(key), KeyedVerifyFrame(key), Frame(FrameMode.Sender, data: SetDelegateData(wallet, key))), tracer: tracer);
        byte[] codeOnWallet = _stateProvider.GetCode(Sender).ToArray();
        TransactionResult walletApproves = Process(FrameTx(nonce: 1, SelfVerifyFrame()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(toWallet.TransactionExecuted, Is.True, toWallet.ErrorDescription);
            Assert.That(codeOnWallet, Is.EqualTo(Eip7851Constants.CreateEcdsaDisabledDelegation(wallet)), "code after the default code redelegates");
            Assert.That(tracer.FrameReceipts![2].ExecutionGasUsed, Is.EqualTo(3 * Eip8038Constants.WarmAccess + Eip7851Constants.SetSelfDelegateWriteGas), "set-delegate execution gas");
            Assert.That(tracer.FrameReceipts[2].StateGasUsed, Is.Zero, "replacing an indicator adds no state");
            Assert.That(walletApproves.TransactionExecuted, Is.True, walletApproves.ErrorDescription);
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(2UL));
        }
    }

    [Test]
    public void Execute_SenderFrameToTheDefaultAccountAddress_LeavesTheSenderCodeless()
    {
        UseBogotaWithFrames(eip7851: true);
        DeploySmartSender([]);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(SelfSignedFrameTx(Frame(FrameMode.Sender, target: Eip8141Constants.DefaultAccountAddress, value: 3, data: SetDelegateData(SetDelegateTarget))), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(_stateProvider.GetBalance(Eip8141Constants.DefaultAccountAddress), Is.EqualTo((UInt256)3));
            Assert.That(_stateProvider.GetCode(Eip8141Constants.DefaultAccountAddress).ToArray(), Is.Empty);
            Assert.That(_stateProvider.GetCode(Sender).ToArray(), Is.Empty, "sender code");
        }
    }

    [Test]
    public void Execute_LegacyTransferToAnAccountDelegatedToDefaultAccount_RunsAsEmptyCode()
    {
        UseBogotaWithFrames(eip7851: true);
        DeployContract(Sender, DefaultAccountDelegation(ecdsaDisabled: true));
        PrivateKey payer = TestItem.PrivateKeys[20];
        DeployContract(payer.Address, [], 1.Ether);
        Transaction transfer = Build.A.Transaction.WithNonce(0).WithTo(Sender).WithValue(7)
            .WithGasLimit(100_000).WithGasPrice(1).SignedAndResolved(payer).TestObject;

        TransactionResult result = Process(transfer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo((UInt256)7));
        }
    }

    [Test]
    public void Execute_VerifyFrameTargetingTheDefaultAccountAddress_IsNotApproved([Values] bool targetsDefaultAccount)
    {
        UseBogotaWithFrames(eip7851: true);
        _stateProvider.CreateAccount(Sender, 1.Ether);
        Address sponsor = TestItem.PrivateKeyD.Address;
        _stateProvider.CreateAccount(sponsor, 1.Ether);
        _stateProvider.CreateAccount(Eip8141Constants.DefaultAccountAddress, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Secp256k1Proof(Sender),
            FrameTxTestFrames.Secp256k1Proof(sponsor),
            DefaultCodeVerifyFrame(FrameFlags.ApproveExecution),
            DefaultCodeVerifyFrame(FrameFlags.ApprovePayment, targetsDefaultAccount ? Eip8141Constants.DefaultAccountAddress : sponsor));
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyD, proofIndex: 1);
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(!targetsDefaultAccount), result.ErrorDescription);
            if (targetsDefaultAccount) Assert.That(result.ErrorDescription, Does.Contain("VERIFY frame reverted"));
        }
    }

    [Test]
    public void Execute_LaterFrameFundsATcreateAccount_ChargesTheEip8360StateGas([Values] bool creatingFrameReverts)
    {
        // A reverted TCREATE leaves an ordinary new account, which pays the same state gas once, not twice.
        UseBogotaWithEip8360();
        byte[] init = Prepare.EvmCode.ForInitOf([(byte)Instruction.PUSH0]).Done;
        byte[] salt = new byte[32];
        Address tcreated = ContractAddress.FromTransientCreate(Observer, salt, init);

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Prepare observer = Prepare.EvmCode.TCreate(init, salt, 0).Op(Instruction.POP);
        DeployContract(Observer, (creatingFrameReverts ? observer.Revert(0, 0) : observer.Op(Instruction.STOP)).Done);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Sender, target: tcreated, value: 3)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(creatingFrameReverts ? TxFrameReceipt.StatusFailure : TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[2].StateGasUsed, Is.EqualTo((ulong)GasCostOf.NewAccountState), "the account's first balance pays new-account state gas once");
            Assert.That(_stateProvider.GetBalance(tcreated), Is.EqualTo((UInt256)3));
            Assert.That(_stateProvider.IsContract(tcreated), Is.False);
        }
    }

    [Test]
    public void Execute_LaterFrameRunsTheCodeOfATcreateAccount()
    {
        // Transient storage is discarded between frames, but a TCREATE account and its code last the whole transaction.
        UseBogotaWithEip8360();
        byte[] runtime = Prepare.EvmCode.Revert(0, 0).Done;
        byte[] init = Prepare.EvmCode.ForInitOf(runtime).Done;
        byte[] salt = new byte[32];
        Address tcreated = ContractAddress.FromTransientCreate(Observer, salt, init);

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.TCreate(init, salt, 0).Op(Instruction.POP).Op(Instruction.STOP).Done);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Sender, target: tcreated)), tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure), "the later frame ran the reverting code");
            Assert.That(_stateProvider.IsContract(tcreated), Is.False);
        }
    }

    [Test]
    public void CallAndRestore_FrameSelfDestructsSameTxContract_DoesNotLeakTheDestroyMarkAcrossTheRestore()
    {
        _spec.IsEip4758Enabled = false;
        byte[] childInitCode = Prepare.EvmCode.PushData(Recipient).Op(Instruction.SELFDESTRUCT).Done;
        byte[] salt = new byte[32];
        Address child = ContractAddress.From(Observer, salt, childInitCode);

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Create2(childInitCode, salt, UInt256.Zero).Op(Instruction.POP).Op(Instruction.STOP).Done);

        TransactionResult result = CallAndRestore(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer)));
        Assert.That(result.TransactionExecuted, Is.True, "the CallAndRestore run executes the self-destructing frame");

        _stateProvider.CreateAccount(child, 0);
        _stateProvider.Set(new StorageCell(child, 0), (UInt256)7);
        _stateProvider.Commit(Spec);

        AssertStorage(child, 0, 7, "CallAndRestore runs with Commit|Restore, so the frame destroy must journal rather than take the un-committed O(1) mark; otherwise the destroyed-this-round set survives the restore and silently drops this later write to the same address");
    }

    [Test]
    public void Execute_PrefixCreatedContractSelfDestructedInBody_AssertFrameReverts_RestoresTheContract()
    {
        _spec.IsEip4758Enabled = false;
        Address factory = TestItem.AddressF;
        Address reverter = TestItem.AddressD;

        byte[] senderRuntime = ApproveCode(FrameFlags.ApproveExecutionAndPayment);
        byte[] senderInit = Prepare.EvmCode.ForInitOf(senderRuntime).Done;
        byte[] senderSalt = new byte[32];
        Address smartSender = ContractAddress.From(factory, senderSalt, senderInit);

        byte[] childRuntime = Prepare.EvmCode.PushData(Beneficiary).Op(Instruction.SELFDESTRUCT).Done;
        byte[] childInit = Prepare.EvmCode.ForInitOf(childRuntime).Done;
        byte[] childSalt = new byte[32];
        childSalt[31] = 1;
        Address child = ContractAddress.From(factory, childSalt, childInit);

        DeployContract(factory, Prepare.EvmCode
            .Create2(senderInit, senderSalt, UInt256.Zero).Op(Instruction.POP)
            .Create2(childInit, childSalt, UInt256.Zero).Op(Instruction.POP)
            .Op(Instruction.STOP).Done);
        _stateProvider.CreateAccount(smartSender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        DeployContract(reverter, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Default, 0, factory, executionGasLimit: 1_000_000,
                stateGasLimit: (ulong)(2 * GasCostOf.NewAccountState + GasCostOf.CodeDepositState * (senderRuntime.Length + childRuntime.Length)),
                UInt256.Zero, default),
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: child),
            Frame(FrameMode.Assert, target: reverter, stateGasLimit: 0));
        tx.SenderAddress = smartSender;

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, "an ASSERT revert leaves the frame transaction included");
            Assert.That(_stateProvider.AccountExists(child), Is.True,
                "a contract created in the validation prefix and self-destructed in a rolled-back body frame must be restored, not finalized for deletion");
            Assert.That(_stateProvider.GetCode(child), Is.SequenceEqualTo(childRuntime), "the restored contract keeps its runtime code");
        }
    }

    [Test]
    public void Execute_PrefixCreatedSenderSelfDestructsUnderEip4758_KeepsItsNonceAndRejectsTheReplay()
    {
        _spec.IsEip4758Enabled = true;
        Address factory = TestItem.AddressF;

        byte[] senderRuntime = BranchOnStackTop(Prepare.EvmCode.CALLDATASIZE().Done,
            whenTrue: Prepare.EvmCode.PushData(Recipient).Op(Instruction.SELFDESTRUCT).Done,
            whenFalse: ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] senderInit = Prepare.EvmCode.ForInitOf(senderRuntime).Done;
        byte[] senderSalt = new byte[32];
        Address smartSender = ContractAddress.From(factory, senderSalt, senderInit);

        DeployContract(factory, Prepare.EvmCode.Create2(senderInit, senderSalt, UInt256.Zero).Op(Instruction.POP).Op(Instruction.STOP).Done);
        _stateProvider.CreateAccount(Recipient, 1);
        _stateProvider.CreateAccount(smartSender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Default, 0, factory, executionGasLimit: 1_000_000,
                stateGasLimit: (ulong)(GasCostOf.NewAccountState + GasCostOf.CodeDepositState * senderRuntime.Length),
                UInt256.Zero, default),
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, data: [1]));
        tx.SenderAddress = smartSender;

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.GreaterThan((UInt256)1), "the SENDER frame swept the sender's balance");
            Assert.That(_stateProvider.AccountExists(smartSender), Is.True, "EIP-4758 never deletes the account");
            Assert.That(_stateProvider.GetCode(smartSender), Is.SequenceEqualTo(senderRuntime));
            Assert.That(_stateProvider.GetNonce(smartSender), Is.EqualTo(2UL), "CREATE2 set the nonce to 1 and the payment approval advanced it");
        }

        _stateProvider.AddToBalance(smartSender, 1.Ether, Spec);
        _stateProvider.Commit(Spec);

        TransactionResult replay = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replay.TransactionExecuted, Is.False);
            Assert.That(replay.Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooLow));
        }
    }

    [Test]
    public void Execute_ContractCreatedBeforeABatchSelfDestructsInIt_BatchUnrolls_RestoresTheContract()
    {
        _spec.IsEip4758Enabled = false;
        Address reverter = TestItem.AddressD;
        byte[] childRuntime = Prepare.EvmCode.PushData(Recipient).Op(Instruction.SELFDESTRUCT).Done;
        byte[] childInit = Prepare.EvmCode.ForInitOf(childRuntime).Done;
        byte[] salt = new byte[32];
        Address child = ContractAddress.From(Observer, salt, childInit);

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Create2(childInit, salt, 5).Op(Instruction.POP).Op(Instruction.STOP).Done, 5);
        DeployContract(reverter, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        TransactionResult result = Process(FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer, stateGasLimit: (ulong)(GasCostOf.NewAccountState + GasCostOf.CodeDepositState * childRuntime.Length)),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: child),
            Frame(FrameMode.Sender, target: reverter)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.AccountExists(child), Is.True);
            Assert.That(_stateProvider.GetCode(child), Is.SequenceEqualTo(childRuntime));
            Assert.That(_stateProvider.GetBalance(child), Is.EqualTo((UInt256)5));
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void Execute_PayerlessRevertingAssertFrame_IsRejectedNotThrown()
    {
        Address reverter = TestItem.AddressD;
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        DeployContract(reverter, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Transaction tx = FrameTx(nonce: 0, Frame(FrameMode.Assert, target: reverter, stateGasLimit: 0));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False, "a frame transaction whose only frame is a reverting ASSERT approves no payer, so it is rejected");
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction), "the empty destroy-list snapshot restore on the ASSERT-revert path must not throw before the never-set-a-payer rejection is reached");
            Assert.That(result.ErrorDescription, Does.Contain("never set a payer"), "rejection is the payer gate reached after the destroy-list rewind, not an earlier well-formedness pre-check");
        }
    }

    [Test]
    public void Execute_BlobCarryingFrameTx_ChargesAndBurnsBlobFee()
    {
        // With base fee 0 the whole gas premium goes to the beneficiary, so the only value that leaves
        // the payer for good is the burned blob fee.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());
        tx.BlobVersionedHashes = [new byte[32]];

        CallOutputTracer tracer = new();
        TransactionResult result = ProcessWithBlobHeader(tx, excessBlobGas: 0, tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True);
        UInt256 spentGas = (UInt256)tracer.GasSpent;
        UInt256 blobFee = ExpectedBlobFee(excessBlobGas: 0, blobCount: 1);
        Assert.That(blobFee, Is.GreaterThan(UInt256.Zero), "blob fee is nonzero at the minimum blob base fee");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetBalance(Beneficiary), Is.EqualTo(spentGas), "beneficiary gets the gas premium only");
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo(1.Ether - spentGas - blobFee), "payer pays the spent gas and the blob fee");
            Assert.That(_stateProvider.GetBalance(Sender) + _stateProvider.GetBalance(Beneficiary),
                Is.EqualTo(1.Ether - blobFee), "the blob fee is burned, not paid to the beneficiary");
        }
    }

    [Test]
    public void Execute_BlobCarryingFrameTx_OnFeeCollectorChain_CollectsBaseFeeAndBlobFee()
    {
        // A fee-collector chain with EIP-4844 collection must route both the base-fee share and the blob
        // fee to the collector, as PayFees does; the nonzero base fee makes the 1559 leg observable.
        Address feeCollector = TestItem.AddressF;
        _spec.FeeCollector = feeCollector;
        _spec.IsEip4844FeeCollectorEnabled = true;

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());
        tx.BlobVersionedHashes = [new byte[32]];

        const ulong baseFee = 7;
        CallOutputTracer tracer = new();
        TransactionResult result = ProcessWithBlobHeader(tx, excessBlobGas: 0, baseFeePerGas: baseFee, tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True);
        UInt256 spentGas = (UInt256)tracer.GasSpent;
        UInt256 blobFee = ExpectedBlobFee(excessBlobGas: 0, blobCount: 1);
        Assert.That(blobFee, Is.GreaterThan(UInt256.Zero), "blob fee is nonzero at the minimum blob base fee");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetBalance(Beneficiary), Is.EqualTo(spentGas), "beneficiary gets the 1-wei premium only");
            Assert.That(_stateProvider.GetBalance(feeCollector), Is.EqualTo(baseFee * spentGas + blobFee),
                "the collector receives both the base-fee share and the blob fee");
            Assert.That(
                _stateProvider.GetBalance(Sender) + _stateProvider.GetBalance(Beneficiary) + _stateProvider.GetBalance(feeCollector),
                Is.EqualTo(1.Ether), "no value is burned - both burned legs go to the collector");
        }
    }

    [Test]
    public void Execute_MaxCost_BlobCarryingFrameTx_PricesBlobLegAtBlobBaseFee()
    {
        // max_cost's blob leg is the blob gas at the block's blob_base_fee, paid from the max_fee budget.
        Transaction tx = MaxCostObserverTx();
        tx.BlobVersionedHashes = [new byte[32]];

        TransactionResult result = ProcessWithBlobHeader(tx, excessBlobGas: 0);

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, BlobFreeMaxCost + ExpectedBlobFee(excessBlobGas: 0, blobCount: 1));
    }

    [Test]
    public void Execute_MaxCost_IsTheGasBudgetAtTheTip()
    {
        TransactionResult result = Process(MaxCostObserverTx());

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, BlobFreeMaxCost);
    }

    /// <summary>Builds the transaction whose body frame stores the <c>max_cost</c> approval collected from the sender.</summary>
    /// <remarks>The sender starts with one ether and nothing else moves its balance before settlement.</remarks>
    private Transaction MaxCostObserverTx()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData(Sender).Op(Instruction.BALANCE).PushData(1.Ether).Op(Instruction.SUB).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        return FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));
    }

    [Test]
    public void Execute_TracingFees_ReportsThePremiumAndTheBurntBaseFee()
    {
        const ulong baseFee = 7;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        FeesTracer tracer = new();
        TransactionResult result = Process(tx, baseFeePerGas: baseFee, tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True);
        // The default 1-wei priority fee makes the beneficiary credit equal the spent gas.
        UInt256 spentGas = _stateProvider.GetBalance(Beneficiary);
        Assert.That(spentGas, Is.Not.EqualTo(UInt256.Zero));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Fees, Is.EqualTo(spentGas), "premium half");
            Assert.That(tracer.BurntFees, Is.EqualTo(spentGas * baseFee), "burnt half");
        }
    }

    [Test]
    public void Execute_RequiredMaxFeeOverflows_RejectedWithoutCreditingBeneficiary()
    {
        // A base fee of 2^255 with an even max_gas wraps required_max_fee to 0 mod 2^256: unchecked, the budget
        // check passes for free and a wrapped fee is collected out of nothing.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Recipient));
        tx.MaxFee = (UInt256.One << 128) - 1;

        TransactionResult result = Process(tx, baseFeePerGas: UInt256.One << 255);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.InsufficientMaxFeePerGasForSenderBalance));
            Assert.That(_stateProvider.GetBalance(Beneficiary), Is.EqualTo(UInt256.Zero), "beneficiary not credited");
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(0UL), "nonce not consumed");
        }
    }

    [Test]
    public void Execute_SenderFrameBeforeExecutionApproval_TransactionInvalid()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, Frame(FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
        }
    }

    [Test]
    public void Execute_VerifyFrameReverts_TransactionInvalid()
    {
        DeploySmartSender(Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
        }
    }

    [Test]
    public void Execute_PaymentApprovalWithoutPriorExecutionApproval_FrameRevertsAndTransactionInvalid()
    {
        // APPROVE(APPROVE_PAYMENT) requires sender_approved == true unless the same APPROVE also
        // grants execution; a lone payment approval as the first frame must revert.
        DeploySmartSender(ApproveCode(FrameFlags.ApprovePayment));
        Transaction tx = FrameTx(nonce: 0, Frame(FrameMode.Verify, flags: FrameFlags.ApprovePayment));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
        }
    }

    [Test]
    public void Execute_SecondPaymentApproval_FrameRevertsButTransactionSucceeds()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Default, flags: FrameFlags.ApprovePayment, target: Observer));

        TransactionResult result = Process(tx);

        // The second APPROVE(APPROVE_PAYMENT) reverts its DEFAULT frame (payer already set), which
        // does not invalidate the transaction; the original payer remains charged.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetBalance(Observer), Is.EqualTo(1.Ether));
        }
    }

    [Test]
    public void Execute_SenderFrameTransfersValue_MovesBalanceToTarget()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        TxFrame verify = SelfVerifyFrame();
        TxFrame transfer = Frame(FrameMode.Sender, target: Recipient, value: 12345);
        Transaction tx = FrameTx(nonce: 0, verify, transfer);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo((UInt256)12345));
        }
        // The codeless target runs empty code in the VM, which creates it and emits the transfer log.
        Assert.That(tracer.FrameReceipts![1].Logs, Has.Length.EqualTo(1), "the EIP-7708 transfer log must land in the frame receipt");
        LogEntry expectedLog = TransferLog.CreateTransfer(Sender, Recipient, 12345);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts[1].Logs[0].Topics, Is.EqualTo(expectedLog.Topics));
            Assert.That(tracer.FrameReceipts[1].Logs[0].Data, Is.EqualTo(expectedLog.Data));
        }
        // Sender pays the value plus the spent gas, so the charge sits between the value alone and
        // value + both frame gas limits.
        UInt256 balance = _stateProvider.GetBalance(Sender);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(balance, Is.LessThan(1.Ether - (UInt256)12345), "value transferred and gas charged");
            Assert.That(balance, Is.GreaterThan(1.Ether - (UInt256)(verify.GasLimit + transfer.GasLimit + 12345)), "unused gas refunded");
        }
    }

    [Test]
    public void Execute_SenderFrameValueExceedsBalance_FrameRevertsButTransactionSucceeds()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient, value: 2.Ether));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(UInt256.Zero));
        }
    }

    [TestCase((byte)0x00, 6UL, TestName = "Execute_TxParam_TxType")]
    [TestCase((byte)0x01, 0UL, TestName = "Execute_TxParam_Nonce")]
    [TestCase((byte)0x03, 1UL, TestName = "Execute_TxParam_MaxPriorityFee")]
    [TestCase((byte)0x04, DefaultMaxFeeWei, TestName = "Execute_TxParam_MaxFee")]
    [TestCase((byte)0x07, 0UL, TestName = "Execute_TxParam_BlobHashCount")]
    [TestCase((byte)0x09, 2UL, TestName = "Execute_TxParam_FrameCount")]
    [TestCase((byte)0x0A, 1UL, TestName = "Execute_TxParam_CurrentFrameIndex")]
    [TestCase((byte)0x0B, DefaultFrameStateGasLimit, TestName = "Execute_TxParam_StateGasLeft")]
    public void Execute_TxParamIntrospection_ExposesTransactionField(byte param, ulong expected)
    {
        Transaction tx = TxParamObserverTx(param);

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, (UInt256)expected);
    }

    /// <summary><c>TXPARAM_STATE_GAS_LEFT</c> moved from 0x0C to 0x0B, so 0x0C halts without EIP-8250, which defines it.</summary>
    [Test]
    public void Execute_TxParamFormerStateGasLeft_ExceptionallyHalts()
    {
        _spec.IsEip8250Enabled = false;
        Transaction tx = TxParamObserverTx(0x0C);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
        }
    }

    [Test]
    public void Execute_TxParamSender_ExposesSenderAddress()
    {
        Transaction tx = TxParamObserverTx(0x02);

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, AddressAsWord(Sender));
    }

    /// <summary>EIP-8141 § TXPARAM: 0x08 and 0x10 are undefined, so code tests for a signature hash claim with a zero <c>msg</c>.</summary>
    [TestCase((byte)0x08, TestName = "Execute_TxParamSigHash_ExceptionallyHalts")]
    [TestCase((byte)0x10, TestName = "Execute_TxParamWideSigHash_ExceptionallyHalts")]
    public void Execute_TxParamFormerSigHash_ExceptionallyHalts(byte param)
    {
        Transaction tx = TxParamObserverTx(param);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
        }
    }

    [Test]
    public void Simulation_MaxCost_PlaceholderCoversSignedSignature()
    {
        UInt256 placeholder = SimulatedMaxCost(signed: false);
        UInt256 signed = SimulatedMaxCost(signed: true);

        Assert.That(placeholder, Is.GreaterThanOrEqualTo(signed));
    }

    /// <summary>The max_cost a frame observes behind a secp256k1 proof frame, run as simulation with its state kept.</summary>
    private UInt256 SimulatedMaxCost(bool signed)
    {
        Transaction tx = MaxCostObserverTx();
        tx.Frames = [FrameTxTestFrames.Secp256k1Proof(TestItem.AddressB), .. tx.Frames!];
        if (signed) FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyB);
        Block block = Build.A.Block.WithNumber(1).WithBeneficiary(Beneficiary).WithTransactions(tx).WithGasLimit(30_000_000).TestObject;
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));

        TransactionResult result = _transactionProcessor.Process(tx, NullTxTracer.Instance, ExecutionOptions.SkipValidationAndCommit);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        return StorageAt(new StorageCell(Observer, 0));
    }

    /// <summary>Builds the transaction whose body frame stores <c>TXPARAM param</c> into the observer's slot 0.</summary>
    private Transaction TxParamObserverTx(byte param)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData(param).Op(Instruction.TXPARAM).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        return FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));
    }

    [TestCase((byte)0x01, 200_000UL, TestName = "Execute_FrameParam_GasLimit")]
    [TestCase((byte)0x02, 1UL, TestName = "Execute_FrameParam_Mode")]
    [TestCase((byte)0x03, 3UL, TestName = "Execute_FrameParam_Flags")]
    [TestCase((byte)0x04, 0UL, TestName = "Execute_FrameParam_DataLength")]
    [TestCase((byte)0x05, 1UL, TestName = "Execute_FrameParam_Status")]
    [TestCase((byte)0x06, 3UL, TestName = "Execute_FrameParam_AllowedScope")]
    [TestCase((byte)0x07, 0UL, TestName = "Execute_FrameParam_AtomicBatch")]
    [TestCase((byte)0x08, 0UL, TestName = "Execute_FrameParam_Value")]
    [TestCase((byte)0x09, 0UL, TestName = "Execute_FrameParam_StateGasLimit")]
    public void Execute_FrameParamIntrospection_ReadsCompletedFrame(byte param, ulong expected)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        // Spec stack order: frameIndex on top, param second.
        DeployContract(Observer, Prepare.EvmCode
            .PushData(param).PushData(0).Op(Instruction.FRAMEPARAM).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, (UInt256)expected);
    }

    [Test]
    public void Execute_FrameParam_StateGasLimit_ReadsDeclaredStateBudget()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0x09).PushData(1).Op(Instruction.FRAMEPARAM).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(),
            new TxFrame(FrameMode.Default, 0, Observer, 200_000, 150_000, UInt256.Zero, default));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, (UInt256)150_000);
    }

    [TestCase((byte)0x0A, TestName = "Execute_FrameParam_ExecutionGasUsed")]
    [TestCase((byte)0x0B, TestName = "Execute_FrameParam_StateGasUsed")]
    public void Execute_FrameParamGasUsed_SplitsTheCompletedFramesDimensions(byte param)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Observer, Prepare.EvmCode
            .PushData(param).PushData(1).Op(Instruction.FRAMEPARAM).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Recipient),
            Frame(FrameMode.Default, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        _stateProvider.Get(new StorageCell(Observer, UInt256.Zero), out UInt256 observed);
        UInt256 stateGasUsed = (UInt256)(ulong)GasCostOf.SSetState;
        if (param == 0x0B)
        {
            Assert.That(observed, Is.EqualTo(stateGasUsed), "the fresh-slot write lands in the state dimension");
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(observed, Is.GreaterThan(UInt256.Zero), "the writing frame spent execution gas too");
                Assert.That(observed, Is.Not.EqualTo(stateGasUsed), "the execution dimension excludes the state charge");
            }
        }
    }

    [Test]
    public void Execute_FrameParamStatusOfCurrentFrame_ExceptionallyHalts()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        // Sentinels either side of the FRAMEPARAM separate the halt from an implementation that pushes zero
        // and runs on, which would leave slot 0 at zero either way: slot 2 is rolled back, slot 1 never runs.
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0xaa).PushData(2).Op(Instruction.SSTORE)
            .PushData(0x05).PushData(1).Op(Instruction.FRAMEPARAM).PushData(0).Op(Instruction.SSTORE)
            .PushData(0xff).PushData(1).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        TxFrame frame = Frame(FrameMode.Default, target: Observer);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), frame);
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        // Reading the current frame's status halts it, which discards its writes but leaves the tx valid.
        Assert.That(result.TransactionExecuted, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[1].ExecutionGasUsed, Is.EqualTo(frame.ExecutionGasLimit),
                "an exceptional halt consumes the frame's execution gas limit");
            AssertStorage(Observer, 1, UInt256.Zero, "the halt is what stopped the frame, not a zero-valued read");
            AssertStorage(Observer, 2, UInt256.Zero, "the halted frame's earlier write is rolled back");
        }
    }

    [Test]
    public void Execute_FrameDataLoad_ReadsAnotherFramesData()
    {
        byte[] frameData = new byte[32];
        frameData.AsSpan().Fill(0x5a);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        // Prose operand order read top-to-bottom: offset on top, frameIndex below.
        DeployContract(Observer, Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.FRAMEDATALOAD).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Recipient, data: frameData),
            Frame(FrameMode.Default, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, new UInt256(frameData, isBigEndian: true));
    }

    [Test]
    public void Execute_FrameDataCopy_UsesMemOffsetDataOffsetLengthFrameIndexOrder()
    {
        // frameData[i] == i; copy 8 bytes from dataOffset 4 into memOffset 0, then MLOAD(0). Operands are
        // memOffset, dataOffset, length, frameIndex top-down; asymmetric so a reversed pop order shows.
        byte[] frameData = new byte[32];
        for (int i = 0; i < frameData.Length; i++) frameData[i] = (byte)i;

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData(1).PushData(8).PushData(4).PushData(0) // frameIndex, length, dataOffset, memOffset (deepest to top)
            .Op(Instruction.FRAMEDATACOPY)
            .PushData(0).Op(Instruction.MLOAD).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Recipient, data: frameData),
            Frame(FrameMode.Default, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        byte[] expected = new byte[32];
        frameData.AsSpan(4, 8).CopyTo(expected); // copied bytes land in the high-order end of the word
        AssertStorage(Observer, 0, new UInt256(expected, isBigEndian: true));
    }

    /// <summary>EIP-8141 § HASCLAIM: 1 only for a claim some proof frame proves, the claim in memory compared byte for byte
    /// with the resolved claim the verifier checked.</summary>
    [TestCase(0, 7, false, 1, TestName = "Execute_HasClaim_ProvenClaim_PushesOne")]
    [TestCase(1, 7, false, 0, TestName = "Execute_HasClaim_OtherKey_PushesZero")]
    [TestCase(0, 8, false, 0, TestName = "Execute_HasClaim_OtherMsg_PushesZero")]
    [TestCase(0, 0, false, 0, TestName = "Execute_HasClaim_ZeroMsgWithoutASigHashClaim_PushesZero")]
    [TestCase(0, 7, true, 0, TestName = "Execute_HasClaim_VerifierWithUpperBytesSet_PushesZero")]
    [TestCase(2, 7, false, 0, TestName = "Execute_HasClaim_OtherVerifier_PushesZero")]
    public void Execute_HasClaim_TestsTheClaimSet(int claim, byte msg, bool dirtyVerifier, int expected)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        UInt256 verifier = AddressAsWord(claim == 2 ? Eip8141Constants.LeanSphincsVerifierAddress : Eip8141Constants.Secp256k1VerifierAddress);
        if (dirtyVerifier) verifier |= UInt256.One << 200;
        DeployContract(Observer, TestClaimInMemory(Prepare.EvmCode.PushData(msg), AddressAsWord(claim == 1 ? TestItem.AddressD : TestItem.AddressB), verifier)
            .PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.DigestProof(TestItem.PrivateKeyC, fill: 1),
            FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 7),
            SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer));

        AssertObserverStored(tx, expected);
    }

    /// <summary>HASCLAIM reads the claim at its memory offset, not at zero.</summary>
    [Test]
    public void Execute_HasClaim_ReadsTheClaimAtItsOffset()
    {
        UInt256 verifier = AddressAsWord(Eip8141Constants.Secp256k1VerifierAddress);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, TestClaimInMemory(Prepare.EvmCode.PushData(7), AddressAsWord(TestItem.AddressB), verifier, offset: 5)
            .PushData(0).Op(Instruction.SSTORE)
            .PushData(TxFrame.MinClaimLength).PushData(0).PushData(verifier).Op(Instruction.HASCLAIM)
            .PushData(1).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 7), SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertStorage(Observer, 0, UInt256.One);
        AssertStorage(Observer, 1, UInt256.Zero);
    }

    /// <summary>A claim over the canonical signature hash matches a zero <c>msg</c>, which stands for it, and the hash itself.</summary>
    [Test]
    public void Execute_HasClaim_SigHashClaim_MatchesAZeroMsgAndTheSigHash([Values] bool zeroMsg)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Secp256k1Proof(TestItem.AddressB), SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));
        UInt256 msg = zeroMsg ? UInt256.Zero : new UInt256(FrameTxSigHash.ComputeValue(tx).Bytes, isBigEndian: true);
        DeployContract(Observer, TestClaimInMemory(Prepare.EvmCode.PushData(msg), AddressAsWord(TestItem.AddressB), AddressAsWord(Eip8141Constants.Secp256k1VerifierAddress))
            .PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyB);

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertStorage(Observer, 0, UInt256.One);
    }

    /// <summary>A claim over the 40-byte signature hash matches 40 zero bytes and the 40-byte hash, never 32 zero bytes.</summary>
    [TestCase(40, false, 1, TestName = "Execute_HasClaim_WideSigHashClaim_MatchesFortyZeroBytes")]
    [TestCase(40, true, 1, TestName = "Execute_HasClaim_WideSigHashClaim_MatchesTheWideSigHash")]
    [TestCase(32, false, 0, TestName = "Execute_HasClaim_WideSigHashClaim_DoesNotMatchThirtyTwoZeroBytes")]
    public void Execute_HasClaim_WideSigHashClaim(int msgLength, bool literalHash, int expected)
    {
        Address verifier = TestItem.AddressD;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(verifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Proof(verifier, Sender.Bytes, new byte[FrameTxSigHash.WideLength], [], 50_000),
            SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer));
        byte[] msg = new byte[msgLength];
        if (literalHash) FrameTxSigHash.Compute(tx, msg);
        byte[] claim = FrameTxTestFrames.ProofData(Sender.Bytes, msg, []);
        DeployContract(Observer, Prepare.EvmCode.StoreDataInMemory(0, claim)
            .PushData(claim.Length).PushData(0).PushData(AddressAsWord(verifier)).Op(Instruction.HASCLAIM)
            .PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);

        AssertObserverStored(tx, expected);
    }

    /// <summary>A 32-byte zero <c>msg</c> stands for the signature hash memoized with the transaction hash, not one computed again.</summary>
    [Test]
    public void Execute_HasClaim_SigHashClaim_ReadsTheMemoizedSigHash()
    {
        Address verifier = TestItem.AddressD;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(verifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Proof(verifier, Sender.Bytes, new byte[Hash256.Size], [], 50_000),
            SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer));
        FrameTxHash.SetHashes(tx);
        Hash256 memo = tx.FrameSigHash!;
        tx.GasPrice += 1;
        Assert.That(FrameTxSigHash.ComputeValue(tx), Is.Not.EqualTo(memo.ValueHash256));
        byte[] claim = FrameTxTestFrames.ProofData(Sender.Bytes, memo.BytesToArray(), []);
        DeployContract(Observer, Prepare.EvmCode.StoreDataInMemory(0, claim)
            .PushData(claim.Length).PushData(0).PushData(AddressAsWord(verifier)).Op(Instruction.HASCLAIM)
            .PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);

        AssertObserverStored(tx, 1);
    }

    /// <summary>A zero <c>msg</c> stands for the signature hash only in a slice that is exactly the claim it declares and only
    /// at 32 or 40 bytes; a zero <c>msg</c> of any other length is literal.</summary>
    [TestCase(32, 66, 1, TestName = "Execute_HasClaim_ZeroMsg_ExactSlice_MatchesTheSigHashClaim")]
    [TestCase(32, 74, 0, TestName = "Execute_HasClaim_ZeroMsg_SliceLongerThanItsClaim_PushesZero")]
    [TestCase(32, 98, 0, TestName = "Execute_HasClaim_ZeroMsg_MaxLengthSliceLongerThanItsClaim_PushesZero")]
    [TestCase(33, 67, 1, TestName = "Execute_HasClaim_LiteralZeroMsgOf33Bytes_MatchesItself")]
    [TestCase(41, 75, 1, TestName = "Execute_HasClaim_LiteralZeroMsgOf41Bytes_MatchesItself")]
    [TestCase(64, 98, 1, TestName = "Execute_HasClaim_LiteralZeroMsgOf64Bytes_MatchesItself")]
    public void Execute_HasClaim_ZeroMsgClaim(int msgLength, int sliceLength, int expected)
    {
        Address verifier = TestItem.AddressD;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(verifier, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, Prepare.EvmCode.StoreDataInMemory(0, FrameTxTestFrames.ProofData(Sender.Bytes, new byte[msgLength], []))
            .PushData(sliceLength).PushData(0).PushData(AddressAsWord(verifier)).Op(Instruction.HASCLAIM)
            .PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Proof(verifier, Sender.Bytes, new byte[msgLength], [], 50_000),
            SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer));

        AssertObserverStored(tx, expected);
    }

    /// <summary>EIP-8141 § HASCLAIM: 3 plus 3 per word and memory expansion for a <c>length</c> a claim can have, a flat 3
    /// and no memory touched for any other.</summary>
    [TestCase(0, 3, 0)]
    [TestCase(65, 3, 0)]
    [TestCase(66, 21, 96)]
    [TestCase(130, 33, 160)]
    [TestCase(131, 3, 0)]
    public void Execute_HasClaim_ChargesPerWordAndMemoryOnlyForAClaimLength(int length, int hasClaimGas, int memorySize)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .Op(Instruction.GAS)
            .PushData(length).PushData(0).PushData(0).Op(Instruction.HASCLAIM).Op(Instruction.POP)
            .Op(Instruction.GAS).Op(Instruction.SWAP1).Op(Instruction.SUB).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.MSIZE).PushData(1).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 7), SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        AssertStorage(Observer, 0, (UInt256)(3 * GasCostOf.VeryLow + (ulong)hasClaimGas + GasCostOf.Base + GasCostOf.Base));
        AssertStorage(Observer, 1, (UInt256)memorySize);
    }

    /// <summary>EIP-8141 <c>frame_data</c>: no frame reads a proof frame's data, so any read of it halts exceptionally, even a
    /// copy of nothing.</summary>
    [Test]
    public void Execute_FrameDataReadOfAProofFrame_Halts(
        [Values(FrameMode.Verify, FrameMode.Sender, FrameMode.Default)] FrameMode reader, [Values(0, 1, 2)] int read)
    {
        TxFrame proof = FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 7);
        byte[] readKey = read switch
        {
            0 => Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.FRAMEDATALOAD).Op(Instruction.POP).Done,
            1 => Prepare.EvmCode.PushData(0).PushData(32).PushData(0).PushData(0).Op(Instruction.FRAMEDATACOPY).Done,
            _ => Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).Op(Instruction.FRAMEDATACOPY).Done,
        };
        if (reader == FrameMode.Verify)
        {
            DeploySmartSender([.. readKey, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)]);

            Assert.That(Process(FrameTx(nonce: 0, proof, SelfVerifyFrame())).TransactionExecuted, Is.False);
            return;
        }

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, [.. readKey, .. Prepare.EvmCode.Op(Instruction.STOP).Done]);
        TxFrame frame = Frame(reader, target: Observer);
        FrameReceiptTracer tracer = new();

        Assert.That(Process(FrameTx(nonce: 0, proof, SelfVerifyFrame(), frame), tracer: tracer).TransactionExecuted, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[2].ExecutionGasUsed, Is.EqualTo(frame.ExecutionGasLimit), "a halt, not a revert");
        }
    }

    [Test]
    public void Execute_Origin_ReturnsFrameCallerPerMode()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] originProbe = Prepare.EvmCode.Op(Instruction.ORIGIN).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;
        DeployContract(Observer, originProbe);
        DeployContract(Recipient, originProbe);
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer),
            Frame(FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            AssertStorage(Observer, 0, AddressAsWord(Eip8141Constants.EntryPointAddress));
            AssertStorage(Recipient, 0, AddressAsWord(Sender));
        }
    }

    [Test]
    public void Execute_TransientStorage_DiscardedBetweenFrames()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        // Copies transient slot 0 to persistent slot 0, then leaves 42 transient: without the
        // between-frames reset the second run would persist the leak.
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0).Op(Instruction.TLOAD).PushData(0).Op(Instruction.SSTORE)
            .PushData(42).PushData(0).Op(Instruction.TSTORE)
            .Op(Instruction.STOP).Done);
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer),
            Frame(FrameMode.Default, target: Observer));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, UInt256.Zero);
    }

    [Test]
    public void Execute_AtomicBatch_FrameFails_RollsBackBatchAndSkipsRemaining()
    {
        Transaction tx = FailingAtomicBatchTx();

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, "payer set by frame 0 outside the batch");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.Frames![1].IsAtomicBatch, Is.True);
            AssertStorage(Observer, 0, UInt256.Zero, "batch frame 1 write rolled back");
            AssertStorage(TestItem.AddressD, 0, UInt256.Zero, "terminal frame skipped, never wrote");
        }
    }

    [TestCase(false, 0, 0, TestName = "Execute_AtomicBatch_FrameFails_NonTracingTracerGetsNoFrameReports")]
    [TestCase(true, 3, 1, TestName = "Execute_AtomicBatch_FrameFails_TracingTracerGetsFrameReports")]
    public void Execute_AtomicBatch_FrameFails_FrameReportsFollowIsTracing(bool isTracing, int frameEnds, int rollbacks)
    {
        Transaction tx = FailingAtomicBatchTx();
        ITxTracer tracer = Substitute.For<ITxTracer, IFrameTxReceiptTracer>();
        tracer.IsTracing.Returns(isTracing);
        IFrameTxReceiptTracer frameTracer = (IFrameTxReceiptTracer)tracer;

        Assert.That(Process(tx, tracer: tracer).TransactionExecuted, Is.True);

        frameTracer.Received(frameEnds).ReportFrameEnd(Arg.Any<int>(), Arg.Any<EvmExceptionType?>());
        frameTracer.Received(rollbacks).ReportFramesRolledBack(1, 2);
        frameTracer.DidNotReceive().ReportFrameTxReceipt(Arg.Any<Address>(), Arg.Any<TxFrameReceipt[]>());
    }

    /// <summary>Frame 1 writes and succeeds, frame 2 reverts, so the batch rolls back and terminal frame 3 is skipped.</summary>
    private Transaction FailingAtomicBatchTx()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        DeployContract(TestItem.AddressD, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        return FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Observer),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Recipient),
            Frame(FrameMode.Sender, target: TestItem.AddressD));
    }

    [Test]
    public void Execute_AtomicBatch_SenderFrameOutsideFailedBatch_StillExecutes()
    {
        // A failed batch skips only the frames IN the batch; frames after its terminal still run, so a
        // sponsor repayment batched with one operation frame is not protected from an outside frame.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
        Address sponsor = TestItem.AddressD;
        DeployContract(sponsor, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);
        DeployContract(Observer, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done); // "repayment" that reverts
        DeployContract(Recipient, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done); // the real operation

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, gasLimit: 200_000, UInt256.Zero, default),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Observer),
            Frame(FrameMode.Sender), // dummy self-call terminates the batch
            Frame(FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
        AssertStorage(Recipient, 0, UInt256.One, "the operation outside the failed batch executed");
        Assert.That(_stateProvider.GetBalance(sponsor), Is.LessThan(1.Ether), "the sponsor paid for it");
    }

    [Test]
    public void Execute_AtomicBatch_ApprovalScopeOnBatchFrame_ReturnsMalformedTransaction()
    {
        // EIP-8141: rejected before any frame runs, by the processor itself since eth_call skips validation.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
        DeployContract(Observer, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            Frame(FrameMode.Default, flags: FrameFlags.ApprovePayment | FrameFlags.AtomicBatch, target: Observer),
            Frame(FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(_stateProvider.GetBalance(Observer), Is.EqualTo(1.Ether), "the sponsor is not charged");
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(0UL), "the sender nonce is not consumed");
        }
    }

    /// <summary>A sponsored frame transaction estimates against the budget its frames fix, not against
    /// the sender's balance.</summary>
    /// <remarks>The regular path bounds the search by the sender's affordability and searches over a gas
    /// limit the frame processor never reads; for a frame transaction the frames fix both.</remarks>
    [Test]
    public void EstimateGas_SponsoredFrameTx_ReturnsTheFrameBudgetForAZeroBalanceSender()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution));
        DeployContract(Observer, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Observer, gasLimit: 200_000, UInt256.Zero, default),
            Frame(FrameMode.Sender, target: Recipient));
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(30_000_000).TestObject;

        CallOutputTracer gasTracer = new();
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        TransactionResult probe = _transactionProcessor.CallAndRestore(tx, gasTracer);
        Assert.That(probe.TransactionExecuted, Is.True, probe.ErrorDescription ?? probe.Error.ToString());

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        GasEstimation estimation = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header)));
        ulong estimate = estimation.Gas;
        string? error = estimation.Error;

        const ulong frameGasSum = 3 * 200_000;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error, Is.Null, "a zero-balance sender must not cap a sponsored estimate");
            Assert.That(estimate, Is.GreaterThanOrEqualTo(
                frameGasSum + (ulong)Eip8141Constants.IntrinsicGasCost + 3 * (ulong)Eip8141Constants.PerFrameGasCost),
                "every frame's own limit is reserved on top of the transaction's intrinsic cost");
        }
    }

    /// <remarks>The frames fix the budget, so a transaction reserving more than the block can hold is not
    /// estimable: the reservation is a figure no block could include.</remarks>
    [Test]
    public void EstimateGas_FrameTxReservingMoreThanTheBlock_ReportsTheBudgetAsUnestimable()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(100_000).TestObject;

        CallOutputTracer gasTracer = new();
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        _transactionProcessor.CallAndRestore(tx, gasTracer);

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        string? error = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header))).Error;

        Assert.That(error, Is.EqualTo(GasEstimator.CannotEstimateGasExceeded));
    }

    /// <remarks>EIP-8037 gives execution and state a block budget each, so a transaction whose combined
    /// reservation exceeds the block gas limit is still includable while neither dimension does.</remarks>
    [Test]
    public void EstimateGas_FrameTxWhoseDimensionsFitTheBlockButWhoseCombinedBudgetDoesNot_IsEstimable()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);

        const ulong blockGasLimit = 30_000_000;
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient, stateGasLimit: 29_900_000));
        tx.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx);
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(blockGasLimit).TestObject;

#pragma warning disable NUnit2045 // Later checks and actions require these output variables in the enclosing scope.
        Assert.That(FrameTxValidation.TryCalculateBlockGasReservations(tx, Spec, out ulong execution, out ulong state), Is.True);
#pragma warning restore NUnit2045
        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, Spec, out _, out _, out ulong maxGas), Is.True);

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        GasEstimation estimation = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header)));
        ulong estimate = estimation.Gas;
        string? error = estimation.Error;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(execution, Is.LessThanOrEqualTo(blockGasLimit), "the execution dimension fits the block");
            Assert.That(state, Is.LessThanOrEqualTo(blockGasLimit), "the state dimension fits the block");
            Assert.That(maxGas, Is.GreaterThan(blockGasLimit), "only the combined budget exceeds it");
            Assert.That(error, Is.Null);
            Assert.That(estimate, Is.EqualTo(maxGas));
        }
    }

    /// <remarks>The state dimension carries a block budget of its own, so a reservation no block can hold in
    /// that dimension alone is unestimable however small the execution dimension is.</remarks>
    [Test]
    public void EstimateGas_FrameTxWhoseStateBudgetAloneExceedsTheBlock_ReportsTheBudgetAsUnestimable()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);

        const ulong blockGasLimit = 30_000_000;
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient, stateGasLimit: 40_000_000));
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(blockGasLimit).TestObject;

        Assert.That(FrameTxValidation.TryCalculateBlockGasReservations(tx, Spec, out ulong execution, out ulong state), Is.True);

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        string? error = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header))).Error;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(execution, Is.LessThanOrEqualTo(blockGasLimit), "the execution dimension fits the block");
            Assert.That(state, Is.GreaterThan(blockGasLimit), "only the state dimension exceeds it");
            Assert.That(error, Is.EqualTo(GasEstimator.CannotEstimateGasExceeded));
        }
    }

    /// <remarks>The mirror of the state case: the execution dimension carries the block budget as well as the
    /// per-transaction cap, so a reservation under that cap but over the block is unestimable, matching what
    /// <see cref="Eip8037BlockGasInclusionCheck"/> refuses even in an empty block.</remarks>
    [Test]
    public void EstimateGas_FrameTxWhoseExecutionBudgetAloneExceedsTheBlock_ReportsTheBudgetAsUnestimable()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);

        const ulong blockGasLimit = 300_000;
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(blockGasLimit).TestObject;

        Assert.That(FrameTxValidation.TryCalculateBlockGasReservations(tx, Spec, out ulong execution, out ulong state), Is.True);

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        string? error = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header))).Error;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(execution, Is.GreaterThan(blockGasLimit), "only the execution dimension exceeds the block");
            Assert.That(execution, Is.LessThanOrEqualTo(Eip7825Constants.DefaultTxGasLimitCap), "the per-tx cap cannot be what fires");
            Assert.That(state, Is.LessThanOrEqualTo(blockGasLimit), "the state dimension fits the block");
            Assert.That(Eip8037BlockGasInclusionCheck.Validate(blockGasLimit, 0, 0, execution, state),
                Is.EqualTo(Eip8037BlockGasInclusionCheck.Outcome.ExecutionDimensionExceeded),
                "an empty block cannot hold this reservation");
            Assert.That(error, Is.EqualTo(GasEstimator.CannotEstimateGasExceeded));
        }
    }

    /// <remarks>Above the EIP-7825 per-transaction cap the frame validator rejects the transaction, so the
    /// estimate must report it unestimable rather than hand back a budget that would fail admission; the cap
    /// binds even where the reservation still fits the block.</remarks>
    [Test]
    public void EstimateGas_FrameTxReservingAboveThePerTxCapButUnderTheBlock_ReportsTheBudgetAsUnestimable()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(),
            new TxFrame(FrameMode.Sender, 0, Recipient,
                executionGasLimit: Eip7825Constants.DefaultTxGasLimitCap, stateGasLimit: 0, UInt256.Zero, default));
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(30_000_000).TestObject;

        CallOutputTracer gasTracer = new();
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        _transactionProcessor.CallAndRestore(tx, gasTracer);

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        string? error = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header))).Error;

        Assert.That(error, Is.EqualTo(GasEstimator.CannotEstimateGasExceeded));
    }

    /// <summary>Frame counts EIP-8141 never admits: an absent list, an empty one, and an oversized one.</summary>
    private static readonly int?[] FrameCountsOutsideTheAdmittedRange = [null, 0, Eip8141Constants.MaxFrames + 1];

    /// <remarks>
    /// A type-6 transaction reaches the frame estimator on its type alone, so a frame count EIP-8141 never
    /// admits must be reported as such: an absent list is not the gas-limit overflow the estimator blamed,
    /// and an empty or oversized one prices into a budget no block can ever spend.
    /// </remarks>
    [Test]
    public void EstimateGas_FrameTxWithAFrameCountOutsideTheAdmittedRange_ReportsTheFrameCount(
        [ValueSource(nameof(FrameCountsOutsideTheAdmittedRange))] int? frameCount)
    {
        Transaction tx = FrameTx(nonce: 0);
        tx.Frames = frameCount is { } count ? RepeatedFrames(count) : null;
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(30_000_000).TestObject;

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        string? error = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header))).Error;

        Assert.That(error, Is.EqualTo(FrameTxValidation.MissingFrames));
    }

    /// <remarks>
    /// The processor dereferences the frame list, and eth_call reaches it without a validator, so it must
    /// refuse the same counts the estimator refuses rather than faulting on the absent list or running an
    /// oversized one frame by frame.
    /// </remarks>
    [Test]
    public void Execute_FrameTxWithAFrameCountOutsideTheAdmittedRange_IsRejectedAsMalformed(
        [ValueSource(nameof(FrameCountsOutsideTheAdmittedRange))] int? frameCount)
    {
        Transaction tx = FrameTx(nonce: 0);
        tx.Frames = frameCount is { } count ? RepeatedFrames(count) : null;

        TransactionResult result = CallAndRestore(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False, "a frame count outside the admitted range executed");
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.MissingFrames));
        }
    }

    /// <summary>A reverting ASSERT frame fails the probe's status but keeps the transaction valid and
    /// its frame budget well-defined, so the estimate is returned rather than reported as a failure.</summary>
    [Test]
    public void EstimateGas_FrameTxWithARevertingAssertFrame_StillReturnsTheFrameBudget()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Assert, target: Recipient));
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(30_000_000).TestObject;

        CallOutputTracer gasTracer = new();
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        TransactionResult probe = _transactionProcessor.CallAndRestore(tx, gasTracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.TransactionExecuted, Is.True, probe.ErrorDescription ?? probe.Error.ToString());
            Assert.That(gasTracer.StatusCode, Is.EqualTo(StatusCode.Failure), "a reverting ASSERT frame fails the probe status");
        }

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        GasEstimation estimation = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header)));
        ulong estimate = estimation.Gas;
        string? error = estimation.Error;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(error, Is.Null, "a reverting ASSERT frame must not fail a frame-budget estimate");
            Assert.That(estimate, Is.GreaterThan(0UL));
        }
    }

    [Test]
    public void Execute_CodelessSenderSelfVerify_WithoutSignature_TransactionInvalid()
    {
        // With no signature at index 0 the VERIFY default code reverts, so no payer is ever set.
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
        }
    }

    [Test]
    public void Execute_CodelessSenderSelfVerify_WithSignature_ApprovesViaDefaultCode()
    {
        // Default code recovers the index-0 signature to the sender and approves, so the transaction is
        // valid without any code being deployed.
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        TransactionResult result = Process(SelfSignedSelfVerifyTx(nonce: 0));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1UL));
        }
    }

    /// <summary>
    /// EIP-8141 <c>APPROVE</c> updates the approval context during execution, so an approval made inside a
    /// nested call is discarded with that call's state changes when it reverts.
    /// </summary>
    /// <remarks>
    /// The sender calls a helper, the helper calls back into the sender to approve and then reverts, and
    /// the sender swallows the failure and returns. Staging the approval for the end of the frame let it
    /// outlive the reverted call and authorize the transaction.
    /// </remarks>
    [Test]
    public void Execute_ApprovalInsideARevertedNestedCall_IsDiscarded()
    {
        DeploySmartSender(ApproveWhenReentered(Observer));
        DeployContract(Observer, ApprovesThroughSenderThenReverts());

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient, value: 5));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("SENDER frame before execution approval"));
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(UInt256.Zero));
        }
    }

    /// <summary>
    /// A payment approval discarded with a reverted nested call leaves no payer behind, so a later
    /// approval still collects <c>max_cost</c> from the sender.
    /// </summary>
    /// <remarks>
    /// The world state restored on the nested revert takes the collection and the nonce with it, so a
    /// payer that outlived the revert would name an account nothing had been taken from.
    /// </remarks>
    [Test]
    public void Execute_PaymentApprovalInsideARevertedNestedCall_IsRetriedAndCollectsMaxCost()
    {
        DeploySmartSender(RetriesPaymentApprovalAfterDiscard(Observer));
        DeployContract(Observer, ApprovesPaymentThroughSenderThenReverts());

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1UL), "the retried approval collected the payment");
        }
    }

    /// <summary>
    /// <c>APPROVE</c>'s payment effects are visible to its caller as soon as the approving call returns,
    /// not only once the frame ends.
    /// </summary>
    /// <remarks>The sender approves in a nested call and then fails its frame unless its own balance
    /// already shows the collected <c>max_cost</c>.</remarks>
    [Test]
    public void Execute_ApprovalInsideANestedCall_CollectsTheMaxCostBeforeItReturns()
    {
        DeploySmartSender(ApproveInNestedCallThenRequireCharged());

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True);
    }

    /// <summary>
    /// The default code approves payment through the same balance guard as the <c>APPROVE</c> opcode, so a
    /// target that cannot cover <c>max_cost</c> reverts the <c>VERIFY</c> frame rather than approving.
    /// </summary>
    /// <remarks>Reporting success after the signature checks alone approved execution and left payment to a
    /// later frame, admitting a transaction with no account able to cover it.</remarks>
    [Test]
    public void Execute_DefaultCodeVerify_WithTargetBelowMaxCost_InvalidatesTheTransaction()
    {
        _stateProvider.CreateAccount(Sender, 1000);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        Transaction tx = ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA, DefaultCodeVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("VERIFY frame reverted"));
        }
    }

    /// <summary>
    /// The default code approves through the same guards as the <c>APPROVE</c> opcode, so a second
    /// self-targeted <c>VERIFY</c> frame is refused instead of approving execution twice.
    /// </summary>
    /// <remarks>
    /// Reporting success after the signature checks alone let the second frame re-approve execution and
    /// silently skip payment because a payer already existed, admitting a transaction the opcode rejects.
    /// </remarks>
    [Test]
    public void Execute_SecondSelfTargetedDefaultCodeVerify_InvalidatesTheTransaction()
    {
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        Transaction tx = ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA, DefaultCodeVerifyFrame(), DefaultCodeVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("VERIFY frame reverted"));
        }
    }

    [Test]
    public void Execute_CodelessEoaSponsor_ApprovesPaymentOnItsOwnProofFrame()
    {
        // The default code reads the proof frame its data names, so a codeless EOA can sponsor a transaction
        // whose sender approved execution through its own code.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
        Address sponsor = TestItem.AddressB;
        _stateProvider.CreateAccount(sponsor, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        Transaction tx = ProvedFrameTx(nonce: 0, TestItem.PrivateKeyB,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            DefaultCodeVerifyFrame(FrameFlags.ApprovePayment, sponsor),
            Frame(mode: FrameMode.Sender, target: Recipient));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetBalance(sponsor), Is.LessThan(1.Ether), "the sponsor pays the gas");
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1UL));
        }
    }

    [Test]
    public void Execute_ProtocolVerifierProof_RecordsNoVerifierInBal()
    {
        // EIP-8141 § Protocol Verifiers: evaluating a protocol verifier reads no state, so it enters no EIP-7928 BAL.
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        Transaction tx = SelfSignedSelfVerifyTx(nonce: 0);

        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        TransactionResult result = tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance);

        Assert.That(result.TransactionExecuted, Is.True);
        BlockAccessListAtIndex bal = tracedState.GetGeneratingBlockAccessList()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bal.GetAccountChanges(Sender), Is.Not.Null, "the sender is accessed and recorded in the BAL");
            Assert.That(bal.GetAccountChanges(Eip8141Constants.Secp256k1VerifierAddress), Is.Null, "the proof frame reads no state");
        }
    }

    [Test]
    public void Execute_ZeroPriorityFee_TouchesBeneficiaryInBalWithoutBalanceChange()
    {
        // EIP-7928: fee accounting accesses the beneficiary even when the priority fee is zero, so
        // the BAL must record an empty entry for it while omitting the zero balance change.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Address beneficiary = TestItem.AddressF;

        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());
        tx.GasPrice = 0; // max_priority_fee_per_gas - zero premium, so the beneficiary credit is zero

        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        TransactionResult result = tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance);

        Assert.That(result.TransactionExecuted, Is.True);
        AccountChangesAtIndex? beneficiaryChanges = tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(beneficiary);
        Assert.That(beneficiaryChanges, Is.Not.Null, "beneficiary accessed and recorded in the BAL");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(beneficiaryChanges!.BalanceChange, Is.Null, "zero balance change omitted");
            Assert.That(beneficiaryChanges.NonceChange, Is.Null);
            Assert.That(beneficiaryChanges.CodeChange, Is.Null);
        }
    }

    /// <remarks>EIP-8250 prices <c>rlp(nonce_keys) || rlp(nonce_seq)</c> as transaction data and charges
    /// <c>KEYED_NONCE_ACCESS_COST</c> per key. The baseline is standard-bound and the keyed transaction floor-bound,
    /// so the extra gas is the floor charge for the added bytes plus the access cost, less the baseline's headroom
    /// over its own floor.</remarks>
    [TestCaseSource(nameof(NonceCalldataCases))]
    public void Execute_KeyedNoncePayload_ChargesItsCalldataCost(UInt256[] nonceKeys, int nonceCalldataBytes)
    {
        IReleaseSpec spec = new WithKeyedNonces(Eip8141Prototype.Instance);
        ((TestSpecProvider)_specProvider).GenesisSpec = spec;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        KeyedNonceManager.ConsumeNonceSet(_stateProvider, Sender, nonceKeys, nonceSeq: 0);
        _stateProvider.Commit(spec);

        Transaction plainTx = FrameTx(nonce: 0, SelfVerifyFrame());
        CallOutputTracer plain = new();
        Assert.That(Process(plainTx, tracer: plain).TransactionExecuted, Is.True);

        Transaction keyed = FrameTx(nonce: 1, SelfVerifyFrame());
        keyed.NonceKeys = nonceKeys;
        CallOutputTracer keyedTracer = new();
        Assert.That(Process(keyed, tracer: keyedTracer).TransactionExecuted, Is.True);

        ulong floorPerByte = spec.GasCosts.TxDataNonZeroMultiplier * spec.GasCosts.TotalCostFloorPerToken;
        plainTx.FrameCalldataStats = FrameTxNonceCalldata.Measure(plainTx);
        FrameTxValidation.TryCalculateGasBudget(plainTx, spec, out _, out ulong plainFloor, out _);
        ulong baselineHeadroom = plain.GasSpent - plainFloor;
        // The plain transaction pays for its own nonce calldata too: the empty key set (0xc0) and nonce 0 (0x80).
        const int plainNonceCalldataBytes = 2;
        Assert.That(keyedTracer.GasSpent - plain.GasSpent, Is.EqualTo((ulong)(nonceCalldataBytes - plainNonceCalldataBytes) * floorPerByte + (ulong)nonceKeys.Length * Eip8250Constants.KeyedNonceAccessCost - baselineHeadroom));
    }

    /// <remarks>The transitions are independent, so an 8141-on / 8250-off window is representable; a key set
    /// carries no replay protection before its fork, so the transaction is rejected rather than run.</remarks>
    [Test]
    public void Execute_KeyedNoncePayloadBeforeTheKeyedNonceFork_IsRejected()
    {
        _spec.IsEip8250Enabled = false;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        Transaction keyed = FrameTx(nonce: 0, SelfVerifyFrame());
        keyed.NonceKeys = [(UInt256)7];
        Assert.That(Process(keyed).TransactionExecuted, Is.False);
    }

    private static IEnumerable<TestCaseData> NonceCalldataCases()
    {
        yield return new TestCaseData(new UInt256[] { 7 }, 3)
            .SetName("Execute_KeyedNoncePayload_ChargesASingleByteKey");
        yield return new TestCaseData(new UInt256[] { 0x0100 }, 4 + 1)
            .SetName("Execute_KeyedNoncePayload_ChargesAKeyCarryingAZeroByte");
        yield return new TestCaseData(FullWidthKeys(2), 2 + 2 * 33 + 1)
            .SetName("Execute_KeyedNoncePayload_ChargesALongFormSequenceHeader");
        yield return new TestCaseData(FullWidthKeys(Eip8250Constants.MaxNonceKeys), 3 + Eip8250Constants.MaxNonceKeys * 33 + 1)
            .SetName("Execute_KeyedNoncePayload_ChargesTheLargestAdmissibleSet");
    }

    /// <summary>The prototype fork with EIP-8250 scheduled: the charge only applies where keyed nonces are consumed.</summary>
    private sealed class WithKeyedNonces(IReleaseSpec spec) : ReleaseSpecDecorator(spec)
    {
        public override bool IsEip8250Enabled => true;
    }

    /// <summary>A strictly increasing set of <paramref name="count"/> keys, each occupying all 32 bytes with no zero byte.</summary>
    private static UInt256[] FullWidthKeys(int count)
    {
        UInt256[] keys = new UInt256[count];
        for (int i = 0; i < count; i++)
        {
            keys[i] = UInt256.MaxValue - (UInt256)(count - 1 - i);
        }

        return keys;
    }

    /// <summary>A VERIFY frame runs as a STATICCALL, so a write inside it halts the frame, and a failed
    /// VERIFY invalidates the transaction.</summary>
    /// <remarks>The write-free case is the control: without it a transaction dropped for any other reason
    /// would satisfy the assertion, and the failure path restores the post-state.</remarks>
    [TestCase(true, ExpectedResult = false, TestName = "Execute_VerifyFrameWritesState_InvalidatesTheTransaction")]
    [TestCase(false, ExpectedResult = true, TestName = "Execute_VerifyFrameWithoutWrite_Executes")]
    public bool Execute_VerifyFrame_IsStatic(bool writesState)
    {
        Prepare code = Prepare.EvmCode;
        if (writesState) code = code.PushData(1).PushData(0).Op(Instruction.SSTORE);
        DeploySmartSender(code
            .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done);

        return Process(FrameTx(nonce: 0, SelfVerifyFrame())).TransactionExecuted;
    }

    /// <summary>EIP-8141: APPROVE in a static context halts exceptionally unless the frame is a VERIFY frame.</summary>
    /// <remarks>The paymaster's frame STATICCALLs the paymaster itself with one byte of input (the frame itself carries
    /// none), and the inner call runs APPROVE(payment). In a VERIFY frame that approves the payer; in a SENDER frame the
    /// inner call halts, no payer is set, and the transaction is invalid.</remarks>
    [TestCase(FrameMode.Verify, ExpectedResult = true, TestName = "Execute_ApproveInAStaticCallOfAVerifyFrame_Approves")]
    [TestCase(FrameMode.Sender, ExpectedResult = false, TestName = "Execute_ApproveInAStaticCallOutsideAVerifyFrame_Halts")]
    public bool Execute_ApproveInAStaticCall_HaltsOutsideAVerifyFrame(FrameMode mode)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
        Address paymaster = TestItem.AddressD;
        byte[] staticCallSelf = Prepare.EvmCode
            .PushData(0).PushData(0).PushData(1).PushData(0).Op(Instruction.ADDRESS).PushData(100_000)
            .Op(Instruction.STATICCALL).Op(Instruction.POP).Op(Instruction.STOP).Done;
        DeployContract(paymaster, BranchOnStackTop(Prepare.EvmCode.Op(Instruction.CALLDATASIZE).Done, ApproveCode(FrameFlags.ApprovePayment), staticCallSelf), 1.Ether);

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            Frame(mode, FrameFlags.ApprovePayment, paymaster));

        return Process(tx).TransactionExecuted;
    }

    [Test]
    public void Execute_ApproveInAStaticCallWithThePayerSet_BurnsTheForwardedGas([Values(FrameMode.Default, FrameMode.Sender)] FrameMode mode)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Address paymaster = TestItem.AddressD;
        byte[] staticCallSelf = Prepare.EvmCode
            .PushData(0).PushData(0).PushData(1).PushData(0).Op(Instruction.ADDRESS).PushData(100_000)
            .Op(Instruction.STATICCALL).Op(Instruction.POP).Op(Instruction.STOP).Done;
        DeployContract(paymaster, BranchOnStackTop(Prepare.EvmCode.Op(Instruction.CALLDATASIZE).Done, ApproveCode(FrameFlags.ApprovePayment), staticCallSelf), 1.Ether);

        FrameReceiptTracer tracer = new();
        Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(mode, FrameFlags.ApprovePayment, paymaster)), tracer: tracer);

        Assert.That(tracer.FrameReceipts![1].GasUsed, Is.GreaterThan(100_000L));
    }

    /// <remarks>The transitions are independent, and static validation is not on the <c>eth_call</c> or
    /// block-building path, so the mode has to be refused here rather than run with assertion semantics.</remarks>
    [Test]
    public void Execute_AssertFrameBeforeTheAssertionFork_IsRejected()
    {
        _spec.IsEip7906Enabled = false;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(result.ErrorDescription, Does.Contain("not enabled"));
        }
    }

    /// <remarks>Driven through <c>CallAndRestore</c> (which runs with <see cref="ExecutionOptions.SkipValidation"/>)
    /// because static validation already refuses these modes; without the processor check the frame would run
    /// as a state-changing DEFAULT and report success.</remarks>
    [TestCase(FrameMode.Assert + 1, TestName = "CallAndRestore_FrameModeJustAboveTheDefinedRange_IsRejected")]
    [TestCase((FrameMode)byte.MaxValue, TestName = "CallAndRestore_FrameModeMaxByte_IsRejected")]
    public void CallAndRestore_UndefinedFrameMode_IsRejected(FrameMode mode)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        TransactionResult result = CallAndRestore(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(mode, target: Observer)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False, "an undefined mode executed instead of being refused");
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.InvalidMode));
        }
    }

    /// <summary>
    /// Every EIP-8141 structural constraint is enforced by the processor, not only by <c>TxValidator</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="ExecutionOptions.SkipValidation"/> entry points reach the processor with no static validation
    /// behind them, so each of these frame lists executed before the check was hoisted: reserved flag bits were
    /// handed to <c>FRAMEPARAM</c> verbatim, a non-<c>SENDER</c> frame's value was transferred out of the entry
    /// point account, an atomic batch marked a failed <c>VERIFY</c> frame skipped instead of invalidating the
    /// transaction, and a frame list above the cap ran every frame in it.
    /// </remarks>
    [TestCaseSource(nameof(StructurallyInvalidFrameLists))]
    public void CallAndRestore_StructurallyInvalidFrameList_IsRejected(TxFrame[] frames, string expectedError)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        TransactionResult result = CallAndRestore(FrameTx(nonce: 0, frames));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False, "a structurally invalid frame list executed");
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(result.ErrorDescription, Is.EqualTo(expectedError));
        }
    }

    private static IEnumerable<TestCaseData> StructurallyInvalidFrameLists()
    {
        TxFrame reserved = Frame(FrameMode.Default, flags: (FrameFlags)((byte)FrameFlags.AtomicBatch << 1), target: Observer);
        TxFrame batched = Frame(FrameMode.Default, flags: FrameFlags.AtomicBatch, target: Observer);

        yield return Case("ReservedFlagBits", FrameTxValidation.InvalidFlags, SelfVerifyFrame(), reserved);
        yield return Case("ValueOnADefaultFrame", FrameTxValidation.ValueOutsideSenderMode,
            SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer, value: 1));
        yield return Case("ExecutionApprovalOffTheSender", FrameTxValidation.ExecutionApprovalWrongTarget,
            Frame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: Observer));
        yield return Case("AtomicBatchOnTheLastFrame", FrameTxValidation.AtomicBatchOnLastFrame, SelfVerifyFrame(), batched);
        yield return Case("AtomicBatchSwallowingAVerifyFrame", FrameTxValidation.AtomicBatchFollowedByVerifyFrame,
            SelfVerifyFrame(), batched, Frame(FrameMode.Verify, target: Observer));
        yield return Case("FrameGasSumOverflow", FrameTxValidation.FrameGasOverflow,
            SelfVerifyFrame(), new TxFrame(FrameMode.Default, 0, Observer, ulong.MaxValue, UInt256.Zero, default));
        yield return Case("MalformedExpiryFrame", FrameTxValidation.InvalidExpiryFrame,
            SelfVerifyFrame(), Frame(FrameMode.Verify, target: Eip8141Constants.ExpiryVerifierAddress, data: new byte[3]));
        yield return Case("EmptyFrameList", FrameTxValidation.MissingFrames);

        TxFrame[] aboveTheCap = new TxFrame[Eip8141Constants.MaxFrames + 1];
        aboveTheCap[0] = SelfVerifyFrame();
        Array.Fill(aboveTheCap, Frame(FrameMode.Default, target: Observer), 1, aboveTheCap.Length - 1);
        yield return new TestCaseData(aboveTheCap, FrameTxValidation.MissingFrames).SetName("CallAndRestore_MoreFramesThanTheCap_IsRejected");

        static TestCaseData Case(string name, string expectedError, params TxFrame[] frames) =>
            new TestCaseData(frames, expectedError).SetName($"CallAndRestore_{name}_IsRejected");
    }

    /// <summary>
    /// A <c>VERIFY</c> frame may only approve execution for the sender, and the codeless-target default code
    /// is held to that too.
    /// </summary>
    /// <remarks>
    /// The default code signals approval straight to the outer loop, bypassing the <c>APPROVE</c> handler's
    /// target check, so this list previously ran: a third party's signature approved execution for the sender
    /// and the following <c>SENDER</c> frame moved the sender's balance and consumed its nonce.
    /// </remarks>
    [Test]
    public void CallAndRestore_ExecutionApprovedByAThirdPartySignature_IsRejected()
    {
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.CreateAccount(Observer, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        Transaction tx = ProvedFrameTx(nonce: 0, TestItem.PrivateKeyB,
            DefaultCodeVerifyFrame(FrameFlags.ApproveExecution, Observer),
            DefaultCodeVerifyFrame(FrameFlags.ApprovePayment, Observer),
            Frame(FrameMode.Sender, target: Recipient, value: 5));

        TransactionResult result = CallAndRestore(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False, "a signature the sender never produced approved execution for it");
            Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.ExecutionApprovalWrongTarget));
        }
    }

    /// <remarks>
    /// The entry point is the caller of every non-<c>SENDER</c> frame, so an unrejected value on one debits
    /// the entry point account. Anyone may fund that address, so the balance is real: before the check was
    /// hoisted this frame moved 3 ETH out of it and the frame observed the transfer through <c>CALLVALUE</c>.
    /// </remarks>
    [Test]
    public void Execute_ValueOnANonSenderFrame_DoesNotDebitTheEntryPoint()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Op(Instruction.STOP).Done);
        _stateProvider.CreateAccount(Eip8141Constants.EntryPointAddress, 7.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer, value: 3.Ether));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.ValueOutsideSenderMode));
            Assert.That(_stateProvider.GetBalance(Eip8141Constants.EntryPointAddress), Is.EqualTo((UInt256)7.Ether));
        }
    }

    // The difference from a VERIFY revert: the body unwinds but the transaction stays valid and pays.
    [TestCase(false, ExpectedResult = StatusCode.Success, TestName = "Execute_AssertFrameAsserts_TransactionSucceeds")]
    [TestCase(true, ExpectedResult = StatusCode.Failure, TestName = "Execute_AssertFrameReverts_TransactionFailsButIsIncluded")]
    public byte Execute_AssertFrame_DecidesTheTransactionOutcomeWithoutInvalidatingIt(bool assertionFails)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, assertionFails
            ? Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done
            : Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Assert, target: Recipient));

        UInt256 balanceBefore = _stateProvider.GetBalance(Sender);
        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(tx, tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True, "an ASSERT revert must not invalidate the transaction");
        AssertStorage(Observer, 0, assertionFails ? UInt256.Zero : UInt256.One,
            "the execution body is kept exactly when the assertion holds");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].StateGasUsed,
                Is.EqualTo(assertionFails ? 0UL : (ulong)GasCostOf.SSetState));
            Assert.That(_stateProvider.GetBalance(Sender), Is.LessThan(balanceBefore), "the payer pays for what ran");
        }
        return tracer.StatusCode;
    }

    // A write halts the static frame, and that halt is an assertion failure like any other.
    [Test]
    public void Execute_AssertFrameWritesState_HaltsAndUnwindsTheBody()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Assert, target: Recipient));

        CallOutputTracer tracer = new();

#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(tx, tracer: tracer).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045
        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Failure));
        AssertStorage(Recipient, 0, UInt256.Zero, "an ASSERT frame cannot write");
        AssertStorage(Observer, 0, UInt256.Zero, "the halted assertion unwound the body");
    }

    // EIP-7906 forbids the APPROVE call, not the permission bits, so an ASSERT frame carrying an
    // unexercised scope is still a valid envelope.
    [Test]
    public void Execute_AssertFrameCarriesAnUnusedApprovalScope_Succeeds()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Assert, FrameFlags.ApprovePayment, target: Recipient));

        CallOutputTracer tracer = new();
#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(tx, tracer: tracer).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045
        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    // Asserted through gas: any rejection fails the assertion, but only an exceptional halt burns the
    // whole gas limit, and that difference is consensus-visible in the frame receipt.
    [Test]
    public void Execute_AssertFrameCallsApprove_HaltsExceptionally()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, ApproveCode(FrameFlags.ApprovePayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        CallOutputTracer approving = new();
        Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, FrameFlags.ApprovePayment, target: Recipient)),
            tracer: approving);

        CallOutputTracer reverting = new();
        Process(FrameTx(nonce: 1, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Observer)),
            tracer: reverting);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(approving.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(approving.GasSpent - reverting.GasSpent, Is.GreaterThan(100_000L),
                "an exceptional halt consumes the assertion frame's whole gas limit");
        }
    }

    [Test]
    public void Execute_AssertFrameCallsApprove_ReportsAStaticCallViolation()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, ApproveCode(FrameFlags.ApprovePayment));

        TestAllTracerWithOutput tracer = new();
        Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, FrameFlags.ApprovePayment, target: Recipient)),
            tracer: tracer);

        Assert.That(tracer.ReportedActionErrors, Does.Contain(EvmExceptionType.StaticCallViolation));
    }

    // The unwind stops at the validation prefix: that state is what the transaction is charged for.
    [Test]
    public void Execute_AssertFrameReverts_KeepsTheValidationPrefix()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Assert, target: Recipient));

#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(tx).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045
        Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1UL),
            "the sender nonce bump is part of the prefix that payment approval committed");
    }

    [Test]
    public void Execute_AssertFrameReverts_KeepsTheConsumedKeyedNonce()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        UInt256[] keys = [1, 7];

        Transaction tx = FrameTx(nonce: 0,
            KeyedSelfVerifyFrame(keys.Length),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Assert, target: Recipient));
        tx.NonceKeys = keys;

        Assert.That(Process(tx).TransactionExecuted, Is.True, "an ASSERT revert must not invalidate the transaction");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetNonce(Sender), Is.Zero, "a keyed transaction leaves the account nonce alone");
            foreach (UInt256 key in keys)
            {
                Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, key)),
                    Is.EqualTo(UInt256.One), "the consumed nonce set stays spent across the assertion revert");
            }
        }
    }

    // An unrolled batch truncates the journal past the prefix snapshot taken inside it, so the failed
    // assertion below would otherwise restore into the future.
    [Test]
    public void Execute_AtomicBatchUnrollsTheApprovingFrame_InvalidatesTheTransaction()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, (FrameFlags.ApproveExecutionAndPayment | FrameFlags.AtomicBatch),
                target: null, gasLimit: 200_000, UInt256.Zero, default),
            Frame(FrameMode.Sender, target: Recipient),
            Frame(FrameMode.Assert, target: Recipient));

        Assert.That(Process(tx).TransactionExecuted, Is.False);
    }

    // A batch unrolling entirely inside the body leaves the assertion running against the restored state.
    [Test]
    public void Execute_AtomicBatchInTheBodyUnrolls_AssertFrameAssertsAgainstTheRestoredState()
    {
        Address assertion = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        DeployContract(assertion, AssertAll((Txtrace(0x01, 0), To32(UInt256.Zero))));

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, FrameFlags.AtomicBatch, target: Observer),
            Frame(FrameMode.Sender, target: Recipient),
            Frame(FrameMode.Assert, target: assertion));

        FrameReceiptTracer tracer = new();

        Assert.That(ProcessTraced(tx, tracer).TransactionExecuted, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess),
                "the batch write has to land for the unroll to have anything to undo");
            Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure),
                "the batch's terminal frame is the one whose failure unrolls it");
            Assert.That(tracer.FrameReceipts[3].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess),
                "the assertion reads the unrolled slot back as empty");
            Assert.That(tracer.FrameReceipts[1].StateGasUsed, Is.Zero,
                "the unrolled write's state charge goes back with its state");
            Assert.That(tracer.FrameReceipts[1].ExecutionGasUsed, Is.Not.Zero,
                "an unrolled frame keeps the execution gas it burned");
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1ul), "an unroll leaves the transaction valid");
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo(1.Ether - (UInt256)tracer.GasSpent),
                "the payer is still charged for the unrolled work");
        }
    }

    // A batch failing before its terminal frame is the only way the rest of a run goes unrun: those frames
    // are skipped (0x2) rather than failed, the terminal frame with them, and the frame past the batch runs.
    [Test]
    public void Execute_AtomicBatchFailsBeforeItsTerminalFrame_SkipsTheRestOfTheRun()
    {
        Address afterBatch = TestItem.AddressD;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(afterBatch, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, FrameFlags.AtomicBatch, target: Recipient),
            Frame(FrameMode.Sender, FrameFlags.AtomicBatch, target: Observer),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Sender, target: afterBatch));

        FrameReceiptTracer tracer = new();

        Assert.That(ProcessTraced(tx, tracer).TransactionExecuted, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure),
                "the frame whose failure unrolls the batch keeps its own failure receipt");
            Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusSkipped));
            Assert.That(tracer.FrameReceipts[3].Status, Is.EqualTo(TxFrameReceipt.StatusSkipped),
                "the terminal frame belongs to the run, so it is skipped with it");
            Assert.That(tracer.FrameReceipts[2].GasUsed, Is.Zero, "a skipped frame burned nothing");
            Assert.That(tracer.FrameReceipts[4].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess),
                "the frame past the batch still runs");
            AssertStorage(Observer, 0, UInt256.Zero, "neither skipped frame wrote");
        }
    }

    // An ASSERT revert leaves the transaction valid, so the assertions behind it never run: skipped (0x2),
    // not failed, and carrying neither gas nor logs.
    [Test]
    public void Execute_AssertFrameFails_SkipsTheAssertionsBehindIt()
    {
        Address passingAssertion = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        DeployContract(passingAssertion, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Assert, target: Recipient),
            Frame(FrameMode.Assert, target: passingAssertion));

        FrameReceiptTracer tracer = new();

        Assert.That(ProcessTraced(tx, tracer).TransactionExecuted, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure),
                "the assertion whose revert discards the body");
            Assert.That(tracer.FrameReceipts[3].Status, Is.EqualTo(TxFrameReceipt.StatusSkipped));
            Assert.That(tracer.FrameReceipts[3].GasUsed, Is.Zero, "a skipped assertion burned nothing");
            Assert.That(tracer.FrameReceipts[3].Logs, Is.Empty);
        }
    }

    // A failure in a later assertion must unwind the whole body, not only what ran after the first.
    [Test]
    public void Execute_SecondAssertFrameFails_UnwindsTheWholeBody()
    {
        // APPROVE is banned in ASSERT, so the passing assertion cannot be the smart sender's own code.
        Address passingAssertion = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(passingAssertion, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Assert, target: passingAssertion),
            Frame(FrameMode.Assert, target: Recipient));

        FrameReceiptTracer tracer = new();

        Assert.That(Process(tx, tracer: tracer).TransactionExecuted, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess),
                "the first assertion has to pass for the second to be the one that unwinds");
            Assert.That(tracer.FrameReceipts[3].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            AssertStorage(Observer, 0, UInt256.Zero, "a failure in the second assertion unwinds the body the first one passed on");
        }
    }

    /// <summary>A frame transaction's <c>CallAndRestore</c> must leave nothing behind, so the same world state
    /// takes the same call again with the same outcome.</summary>
    /// <remarks><c>EstimateFrameTx</c> prices the signed reservation without re-executing, so the repeat here
    /// stands in for the <c>eth_call</c> traffic that shares one world state with the estimator's probe.</remarks>
    [Test]
    public void CallAndRestore_RepeatedAgainstOneWorldState_LeavesNoStateAndEstimates()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Recipient));
        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(30_000_000).TestObject;

        FrameReceiptTracer firstTracer = new();
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        TransactionResult first = _transactionProcessor.CallAndRestore(tx, firstTracer);
        UInt256 nonceBetween = _stateProvider.GetNonce(Sender);
        UInt256 balanceBetween = _stateProvider.GetBalance(Sender);

        FrameReceiptTracer secondTracer = new();
        TransactionResult second = _transactionProcessor.CallAndRestore(tx, secondTracer);

        GasEstimator estimator = new(_transactionProcessor, _stateProvider);
        GasEstimation estimation = estimator.Estimate(tx, new BlockExecutionContext(header, _specProvider.GetSpec(header)));
        ulong estimate = estimation.Gas;
        string? error = estimation.Error;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.TransactionExecuted, Is.True, first.ErrorDescription ?? first.Error.ToString());
            Assert.That(nonceBetween, Is.EqualTo(UInt256.Zero), "the first call left a nonce bump behind");
            Assert.That(balanceBetween, Is.EqualTo(1.Ether), "the first call left a payer charge behind");
            Assert.That(second.TransactionExecuted, Is.True, second.ErrorDescription ?? second.Error.ToString());
            Assert.That(firstTracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess), "the first call did not run the body to completion");
            Assert.That(secondTracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess), "the repeat did not run the body to completion");
            Assert.That(secondTracer.GasSpent, Is.EqualTo(firstTracer.GasSpent), "the repeat ended differently from the first call");
            Assert.That(error, Is.Null);
            Assert.That(estimate, Is.GreaterThan((ulong)GasCostOf.Transaction), "the estimate collapsed to the regular-path lower bound");
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(0ul), "the repeat or the estimate left a nonce bump behind");
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo(1.Ether), "the repeat or the estimate left a payer charge behind");
        }
    }

    /// <summary>Every frame's execution reaches an instruction tracer, so <c>debug_traceTransaction</c>
    /// reports steps for a frame transaction.</summary>
    /// <remarks>Asserted on both frames because each runs through its own top-level VM state, so a trace
    /// covering only the validation prefix would still be non-empty.</remarks>
    [Test]
    public void Execute_InstructionTracer_ReceivesTheStepsOfEveryFrame()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        GethLikeTxMemoryTracer tracer = new(tx, GethTraceOptions.Default);

        Assert.That(Process(tx, tracer: tracer).TransactionExecuted, Is.True);

        GethTxTraceEntry[] entries = [.. tracer.BuildResult().Entries];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries, Has.Some.Property(nameof(GethTxTraceEntry.Opcode)).EqualTo(nameof(Instruction.APPROVE)), "the validation prefix is traced");
            Assert.That(entries, Has.Some.Property(nameof(GethTxTraceEntry.Opcode)).EqualTo(nameof(Instruction.SSTORE)), "the execution frame is traced");
        }
    }

    [TestCase((ulong)GasCostOf.SSetState, TxFrameReceipt.StatusFailure, 0UL, 0UL, false)]
    [TestCase((ulong)GasCostOf.SSetState, TxFrameReceipt.StatusFailure, 0UL, 0UL, true)]
    [TestCase((ulong)(GasCostOf.SSetState + GasCostOf.NewAccountState), TxFrameReceipt.StatusSuccess, 1UL, (ulong)(GasCostOf.SSetState + GasCostOf.NewAccountState), false)]
    [TestCase((ulong)(GasCostOf.SSetState + GasCostOf.NewAccountState), TxFrameReceipt.StatusSuccess, 1UL, (ulong)(GasCostOf.SSetState + GasCostOf.NewAccountState), true)]
    public void Execute_PaymentApprovalChargesSenderCreationToTheApprovingFrame(
        ulong stateGasLimit,
        byte expectedStatus,
        ulong expectedStorage,
        ulong expectedStateGasUsed,
        bool emptyNonceKeys)
    {
        Address sponsorA = TestItem.AddressD;
        Address sponsorB = TestItem.AddressF;
        DeployContract(sponsorA,
            Prepare.EvmCode
                .PushData(1).PushData(0).Op(Instruction.SSTORE)
                .PushData((byte)FrameFlags.ApprovePayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done,
            1.Ether);
        DeployContract(sponsorB, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);

        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Secp256k1Proof(Sender),
            DefaultCodeVerifyFrame(FrameFlags.ApproveExecution),
            new TxFrame(FrameMode.Default, FrameFlags.ApprovePayment, sponsorA, executionGasLimit: 200_000, stateGasLimit, UInt256.Zero, default),
            new TxFrame(FrameMode.Default, FrameFlags.ApprovePayment, sponsorB, executionGasLimit: 200_000, stateGasLimit: 200_000, UInt256.Zero, default));
        if (emptyNonceKeys) tx.NonceKeys = [];
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(expectedStatus));
            Assert.That(tracer.FrameReceipts[2].StateGasUsed, Is.EqualTo(expectedStateGasUsed));
            AssertStorage(sponsorA, 0, (UInt256)expectedStorage);
        }
    }

    [Test]
    public void Execute_PaymentApprovalChargesCreationOfASenderEmptiedByAnEarlierFrame([Values] bool emptyNonceKeys)
    {
        Address sponsor = TestItem.AddressD;
        _stateProvider.CreateAccount(Sender, 1);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(sponsor, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);

        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Secp256k1Proof(Sender),
            DefaultCodeVerifyFrame(FrameFlags.ApproveExecution),
            Frame(FrameMode.Sender, target: Recipient, value: 1),
            new TxFrame(FrameMode.Default, FrameFlags.ApprovePayment, sponsor, executionGasLimit: 200_000, (ulong)GasCostOf.NewAccountState, UInt256.Zero, default));
        if (emptyNonceKeys) tx.NonceKeys = [];
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![3].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[3].StateGasUsed, Is.EqualTo((ulong)GasCostOf.NewAccountState));
            Assert.That(_stateProvider.GetBalance(Recipient), Is.EqualTo(UInt256.One));
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1UL));
        }
    }

    [TestCase((byte)FrameFlags.ApprovePayment, TestName = "Execute_RefusedApproval_PayerAlreadySet_ChargesMemoryExpansion")]
    [TestCase((byte)FrameFlags.ApproveExecution, TestName = "Execute_RefusedApproval_ScopeNotAllowed_ChargesMemoryExpansion")]
    [TestCase((byte)FrameFlags.AtomicBatch, TestName = "Execute_RefusedApproval_ScopeBeyondMask_ChargesMemoryExpansion")]
    public void Execute_RefusedApprovalChargesTheMemoryExpansionOfItsReturnData(byte scope)
    {
        const ulong returnDataMemoryExpansionGas = 98;
        Address withoutReturnData = TestItem.AddressD;
        Address withReturnData = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(withoutReturnData, Prepare.EvmCode.PushData(scope).PushData(0).PushData(0).Op(Instruction.APPROVE).Done);
        DeployContract(withReturnData, Prepare.EvmCode.PushData(scope).PushData(1024).PushData(0).Op(Instruction.APPROVE).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Default, flags: FrameFlags.ApprovePayment, target: withoutReturnData),
            Frame(FrameMode.Default, flags: FrameFlags.ApprovePayment, target: withReturnData));

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[2].GasUsed - tracer.FrameReceipts[1].GasUsed, Is.EqualTo(returnDataMemoryExpansionGas));
        }
    }

    /// <summary>A codeless target of a non-<c>VERIFY</c> frame runs empty code in the VM, warming it.</summary>
    /// <remarks>Routing it to default code instead would skip the EVM and leave it cold.</remarks>
    [Test]
    public void Execute_DefaultFrameTargetsCodelessAccount_WarmsIt()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Address observed = TestItem.AddressD;
        Address unobserved = TestItem.AddressF;
        DeployContract(Observer, Prepare.EvmCode.PushData(observed).Op(Instruction.BALANCE).Op(Instruction.POP).Op(Instruction.STOP).Done);

        FrameReceiptTracer targeted = new();
        Assert.That(Process(FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Default, target: observed), Frame(FrameMode.Sender, target: Observer)),
            tracer: targeted).TransactionExecuted, Is.True);

        FrameReceiptTracer untouched = new();
        Assert.That(Process(FrameTx(nonce: 1, SelfVerifyFrame(),
            Frame(FrameMode.Default, target: unobserved), Frame(FrameMode.Sender, target: Observer)),
            tracer: untouched).TransactionExecuted, Is.True);

        ulong observerGas = targeted.FrameReceipts![2].GasUsed;
        ulong baselineGas = untouched.FrameReceipts![2].GasUsed;
        using (Assert.EnterMultipleScope())
        {
            // Both must actually run the BALANCE: a halted or skipped frame's gas cancels out of the spread.
            Assert.That(targeted.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(untouched.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That((long)baselineGas - (long)observerGas,
                Is.EqualTo((long)(Eip8038Constants.ColdAccountAccess - Eip8038Constants.WarmAccess)),
                "the earlier frame warmed its codeless target, so the observer's BALANCE pays the warm "
                + "access where the baseline pays the cold one");
        }
    }

    /// <summary>A frame whose resolved target is a precompile executes the precompile.</summary>
    /// <remarks>The frame pays warm entry access on top, precompiles being pre-warmed by EIP-2929.</remarks>
    [TestCase(FrameMode.Default, 1, 18UL, TestName = "Execute_FrameTargetsPrecompile_RunsIt(DEFAULT, one byte)")]
    [TestCase(FrameMode.Default, 64, 21UL, TestName = "Execute_FrameTargetsPrecompile_RunsIt(DEFAULT, two words)")]
    [TestCase(FrameMode.Sender, 1, 18UL, TestName = "Execute_FrameTargetsPrecompile_RunsIt(SENDER)")]
    [TestCase(FrameMode.Assert, 1, 18UL, TestName = "Execute_FrameTargetsPrecompile_RunsIt(ASSERT)")]
    [TestCase(FrameMode.Verify, 1, 18UL, TestName = "Execute_FrameTargetsPrecompile_RunsIt(VERIFY)")]
    public void Execute_FrameTargetsPrecompile_RunsIt(FrameMode mode, int dataLength, ulong identityGas)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] data = new byte[dataLength];
        data.AsSpan().Fill(0xab);

        FrameReceiptTracer tracer = new();
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(mode, target: IdentityPrecompile.Address, data: data));

        Assert.That(Process(tx, tracer: tracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
            Assert.That(tracer.FrameReceipts[1].GasUsed, Is.EqualTo(identityGas + Eip8038Constants.WarmAccess),
                "the frame must be charged for the precompile it ran, plus its warm entry access");
        }
    }

    /// <summary>A <c>SENDER</c> frame's value reaches a precompile target, transfer log included.</summary>
    /// <remarks><c>SENDER</c> is the only mode a frame may carry value in.</remarks>
    [Test]
    public void Execute_SenderFrameWithValueTargetsPrecompile_TransfersAndRunsIt()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        UInt256 value = 1_000_000;

        FrameReceiptTracer tracer = new();
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: IdentityPrecompile.Address, value: value, data: new byte[32]));

        Assert.That(Process(tx, tracer: tracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            // The precompile account is not alive, so the transfer also pays the NEW_ACCOUNT state cost.
            Assert.That(tracer.FrameReceipts![1].GasUsed,
                Is.EqualTo(18UL + Eip8038Constants.WarmAccess + (ulong)GasCostOf.NewAccountState),
                "the frame must be charged for the precompile it ran, plus its entry charge");
            Assert.That(_stateProvider.GetBalance(IdentityPrecompile.Address), Is.EqualTo(value), "the value must reach the target");
            Assert.That(tracer.FrameReceipts[1].Logs, Has.Length.EqualTo(1), "the EIP-7708 transfer log must land in the frame receipt");
        }

        // The VM builds the log from its own caller/executing account, not the processor's.
        LogEntry transferLog = tracer.FrameReceipts![1].Logs[0];
        LogEntry expected = TransferLog.CreateTransfer(Sender, IdentityPrecompile.Address, in value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(transferLog.Topics, Is.EqualTo(expected.Topics), "the transfer log must name the sender and the precompile, in that order");
            Assert.That(transferLog.Data, Is.EqualTo(expected.Data), "the transfer log must carry the transferred value");
        }
    }

    /// <summary>A precompile that rejects its input fails the frame that targeted it.</summary>
    /// <remarks>The rejection is an exceptional halt, so the frame forfeits its whole gas limit. In a
    /// <c>VERIFY</c> frame that halt invalidates the transaction, which then reports no receipts at all.</remarks>
    [TestCase(FrameMode.Default, TestName = "Execute_FrameTargetsPrecompileThatRejectsItsInput_FailsTheFrame(DEFAULT)")]
    [TestCase(FrameMode.Verify, TestName = "Execute_FrameTargetsPrecompileThatRejectsItsInput_FailsTheFrame(VERIFY)")]
    public void Execute_FrameTargetsPrecompileThatRejectsItsInput_FailsTheFrame(FrameMode mode)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] notOnTheCurve = new byte[128];
        notOnTheCurve.AsSpan().Fill(0xff);

        FrameReceiptTracer tracer = new();
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(mode, target: BN254AddPrecompile.Address, data: notOnTheCurve));

        TransactionResult result = Process(tx, tracer: tracer);

        if (mode == FrameMode.Verify)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.TransactionExecuted, Is.False);
                Assert.That(result.ErrorDescription, Does.Contain("VERIFY frame reverted"),
                    "the halt invalidates the whole transaction, not just the frame that took it");
            }

            return;
        }

        Assert.That(result.TransactionExecuted, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[1].GasUsed, Is.EqualTo(200_000UL), "an exceptional halt consumes the frame's gas limit");
        }
    }

    /// <summary>A <c>VERIFY</c> frame targeting a precompile approves nothing.</summary>
    /// <remarks>
    /// The precompile takes the place of the default code, and only the default code approves. Only the
    /// payment scope is exercised: an execution approval would have to target the sender.
    /// </remarks>
    [Test]
    public void Execute_VerifyFrameTargetsPrecompile_ApprovesNothing()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
        Transaction tx = FrameTx(nonce: 0,
            Frame(FrameMode.Verify, FrameFlags.ApproveExecution),
            Frame(FrameMode.Verify, FrameFlags.ApprovePayment, target: IdentityPrecompile.Address));

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(result.ErrorDescription, Does.Contain("never set a payer"),
                "the frame itself must succeed, leaving the transaction unpaid rather than reverted");
        }
    }

    [Test]
    public void Execute_FrameTargetIsAPrecompile_PaysWarmEntryAccessWhereAColdAccountPaysCold()
    {
        // create_evm_from_frame charges the target's access; EIP-2929 pre-warms every precompile.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        // The baseline still runs the precompile over its empty input, which the STOP target does not.
        long identityBaseGas = (long)IdentityPrecompile.Instance.BaseGasCost(Spec);

        Assert.That(EntryGasDelta(Recipient, IdentityPrecompile.Address) + identityBaseGas,
            Is.EqualTo((long)(Eip8038Constants.ColdAccountAccess - Eip8038Constants.WarmAccess)),
            "a cold account target must pay cold entry access where a precompile pays warm");
    }

    [Test]
    public void Execute_FrameGasBelowItsTargetAccess_LeavesTheTargetOutOfTheBal()
    {
        // EIP-7928: the deadness query is itself a recorded read, so it must sit behind the access charge.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        TxFrame frame = new(FrameMode.Sender, flags: FrameFlags.None, Recipient,
            gasLimit: Eip8038Constants.ColdAccountAccess - 1, value: 1, default);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), frame);
        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;

        Assert.That(tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance).TransactionExecuted, Is.True);

        BlockAccessListAtIndex bal = tracedState.GetGeneratingBlockAccessList()!;
        Assert.That(bal.GetAccountChanges(Recipient), Is.Null,
            "a frame that cannot pay its target's access must not read the target");
    }

    [Test]
    public void Execute_FrameTargetDesignatesItself_HaltsOnTheDesignatorBytes()
    {
        // Designations are resolved once, so the frame ends up executing the designator itself.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. Observer.Bytes]);

        TxFrame frame = Frame(FrameMode.Default, target: Observer);
        FrameReceiptTracer tracer = new();

        Assert.That(Process(FrameTx(nonce: 0, SelfVerifyFrame(), frame), tracer: tracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[1].GasUsed, Is.EqualTo(frame.ExecutionGasLimit),
                "the halt consumes the frame's whole execution limit whatever its designation access cost");
            Assert.That(tracer.FrameReceipts[1].StateGasUsed, Is.Zero,
                "a halted frame commits no state, so it owes no state gas");
        }
    }

    [Test]
    public void Execute_TwoFramesShareATarget_ChargesColdAccessAgainOnlyWhenTheFirstReverted()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        FrameReceiptTracer succeeding = new();
        Assert.That(Process(FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Recipient), Frame(FrameMode.Default, target: Recipient)),
            tracer: succeeding).TransactionExecuted, Is.True);

        FrameReceiptTracer reverting = new();
        Assert.That(Process(FrameTx(nonce: 1, SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer), Frame(FrameMode.Default, target: Observer)),
            tracer: reverting).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(succeeding.FrameReceipts![1].GasUsed, Is.EqualTo(Eip8038Constants.ColdAccountAccess),
                "the first frame finds its target cold");
            Assert.That(succeeding.FrameReceipts[2].GasUsed, Is.EqualTo(Eip8038Constants.WarmAccess),
                "the shared journal carries the warm touch into the next frame");
            Assert.That(reverting.FrameReceipts![2].GasUsed, Is.EqualTo(reverting.FrameReceipts[1].GasUsed),
                "a reverting frame rolls its warm touch back, so the next frame pays cold again");
        }
    }

    [Test]
    public void Execute_FrameGasBelowItsEntryCharge_FailsConsumingTheWholeFrameLimit()
    {
        // create_evm_from_frame raises instead of building the EVM, so the frame halts exceptionally.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        TxFrame frame = new(FrameMode.Default, flags: FrameFlags.None, Recipient,
            gasLimit: Eip8038Constants.ColdAccountAccess - 1, UInt256.Zero, default);
        FrameReceiptTracer tracer = new();

        Assert.That(Process(FrameTx(nonce: 0, SelfVerifyFrame(), frame), tracer: tracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[1].GasUsed, Is.EqualTo(Eip8038Constants.ColdAccountAccess - 1),
                "a frame failing at entry consumes its whole gas limit");
        }
    }

    [Test]
    public void Execute_DefaultCodeFrame_PaysItsTargetAccess()
    {
        // EIP-8141: the entry charge is taken before dispatch, so it applies to the default code too -
        // a codeless target must not verify for free where a deployed one pays its access.
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        FrameReceiptTracer tracer = new();
#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(SelfSignedSelfVerifyTx(nonce: 0), tracer: tracer).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045

        Assert.That(tracer.FrameReceipts![1].GasUsed, Is.EqualTo(Eip8038Constants.WarmAccess),
            "the default code draws no execution gas of its own, leaving the warm sender's entry access");
    }

    [Test]
    public void Execute_DefaultCodeFrameGasBelowItsTargetAccess_InvalidatesTheTransaction()
    {
        // The entry charge precedes the default code, so a VERIFY frame that cannot cover it halts
        // exceptionally before evaluating it, which invalidates the transaction.
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        TxFrame frame = new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null,
            executionGasLimit: Eip8038Constants.WarmAccess - 1, DefaultFrameStateGasLimit, UInt256.Zero, default);

        TransactionResult result = Process(SelfSignedSelfVerifyTx(nonce: 0, verifyFrame: frame));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
        }
    }

    [Test]
    public void Execute_FrameValueExceedingTheCallerBalance_RevertsConsumingTheEntryCharge()
    {
        // EIP-8141: the entry charge is taken before the balance check, and the revert consumes the gas
        // charged so far. EIP-7928 does not unwind the read the charge prices, so the target is recorded.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient, value: 2.Ether));
        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;

        FrameReceiptTracer tracer = new();
        Assert.That(tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), tracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
            Assert.That(tracer.FrameReceipts[1].GasUsed, Is.EqualTo(Eip8038Constants.ColdAccountAccess),
                "an unfundable value transfer reverts owing the entry charge, not the whole frame limit");
            Assert.That(tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(Recipient), Is.Not.Null,
                "the entry charge prices reading the target, so the read stands after the revert");
        }
    }

    [TestCase(false, TestName = "Execute_FrameTargetingDelegatedAccount_PaysTheDelegateAccess(contract designation)")]
    [TestCase(true, TestName = "Execute_FrameTargetingDelegatedAccount_PaysTheDelegateAccess(precompile designation)")]
    public void Execute_FrameTargetingDelegatedAccount_PaysTheDelegateAccess(bool designatePrecompile)
    {
        // resolve_delegated_code_address charges the designated address's access on top of the target's own.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
        Address designated = designatePrecompile ? IdentityPrecompile.Address : Recipient;
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. designated.Bytes]);

        ulong expected = designatePrecompile ? Eip8038Constants.WarmAccess : Eip8038Constants.ColdAccountAccess;

        Assert.That(EntryGasDelta(Observer, Recipient), Is.EqualTo((long)expected),
            "resolving the designation must charge the access of the designated address");
    }

    [Test]
    public void Execute_FrameGasCoveringOnlyTheTargetAccess_FailsOnTheDelegateAccess()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]);

        TxFrame frame = new(FrameMode.Default, flags: FrameFlags.None, Observer,
            gasLimit: Eip8038Constants.ColdAccountAccess, UInt256.Zero, default);
        FrameReceiptTracer tracer = new();

        Assert.That(Process(FrameTx(nonce: 0, SelfVerifyFrame(), frame), tracer: tracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure),
                "gas covering only the target access must not reach the designated code");
            Assert.That(tracer.FrameReceipts[1].GasUsed, Is.EqualTo(Eip8038Constants.ColdAccountAccess),
                "a frame failing at entry consumes its whole gas limit");
        }
    }

    [Test]
    public void Execute_FrameGasCoveringOnlyTheTargetAccess_LeavesTheDesignatedAccountOutOfTheBal()
    {
        // EIP-7928: the designated code is read only once its access is paid for.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]);

        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        TxFrame frame = new(FrameMode.Default, flags: FrameFlags.None, Observer,
            gasLimit: Eip8038Constants.ColdAccountAccess, UInt256.Zero, default);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), frame);
        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;

        Assert.That(tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance).TransactionExecuted, Is.True);

        BlockAccessListAtIndex bal = tracedState.GetGeneratingBlockAccessList()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bal.GetAccountChanges(Observer), Is.Not.Null, "the target is read to find the designation");
            Assert.That(bal.GetAccountChanges(Recipient), Is.Null,
                "a frame that cannot pay the designation access must not read the designated account");
        }
    }

    [Test]
    public void Execute_FrameTargetDesignatesAPrecompile_RecordsThePrecompileInTheBal()
    {
        // EIP-7928: the precompile branch asks the repository for nothing, so only the explicit read records it.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. IdentityPrecompile.Address.Bytes]);

        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

        Assert.That(Process(tracedProcessor, tx).TransactionExecuted, Is.True);

        BlockAccessListAtIndex bal = tracedState.GetGeneratingBlockAccessList()!;
        Assert.That(bal.GetAccountChanges(IdentityPrecompile.Address), Is.Not.Null,
            "resolving a designation accesses the designated precompile");
    }

    /// <summary>
    /// EIP-7702 suppression follows the address a precompile has been moved <em>to</em> by a state override,
    /// not the address the spec lists: a designation to the new address still executes as empty code.
    /// </summary>
    /// <remarks>
    /// Only the repository dispatches, and under an override it and the spec disagree about which address
    /// holds the precompile; asking the spec would decide "not a precompile" and then run one anyway.
    /// </remarks>
    [Test]
    public void Execute_FrameTargetDesignatesAMovedPrecompile_DoesNotExecuteIt()
    {
        Address movedTo = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. movedTo.Bytes]);

        FrameReceiptTracer tracer = new();
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(BuildProcessor(_stateProvider, MovedPrecompile(IdentityPrecompile.Address, movedTo)),
            tx, tracer: tracer).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045

        // The target and the designation are both cold — the latter because a moved precompile is no
        // longer in the spec's EIP-2929 pre-warm set — and nothing beyond those two accesses runs.
        Assert.That(tracer.FrameReceipts![1].GasUsed, Is.EqualTo(2 * Eip8038Constants.ColdAccountAccess),
            "the moved precompile must not execute through the designation");
    }

    /// <summary>
    /// A code override on a precompile's address makes it dispatch as code, so a designation to it runs that
    /// code instead of being suppressed to empty — whether or not the precompile was also moved away.
    /// </summary>
    /// <remarks>The two override fields apply independently, so the plain code override needs no move.</remarks>
    [TestCase(true, TestName = "Execute_FrameTargetDesignatesAnOverriddenPrecompile_RunsTheCode(moved away too)")]
    [TestCase(false, TestName = "Execute_FrameTargetDesignatesAnOverriddenPrecompile_RunsTheCode(code override only)")]
    public void Execute_FrameTargetDesignatesAnOverriddenPrecompile_RunsTheCode(bool alsoMovedAway)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. IdentityPrecompile.Address.Bytes]);

        OverridableCodeInfoRepository repository = alsoMovedAway
            ? MovedPrecompile(IdentityPrecompile.Address, TestItem.AddressF)
            : new OverridableCodeInfoRepository(new EthereumCodeInfoRepository(_stateProvider), _stateProvider);
        repository.SetCodeOverride(Spec, IdentityPrecompile.Address,
            new CodeInfo(Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done));

        FrameReceiptTracer tracer = new();
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(BuildProcessor(_stateProvider, repository), tx, tracer: tracer).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045

        // Empty code cannot revert, so the failure is the override code having run.
        Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure),
            "an overridden precompile address must dispatch as code");
    }

    /// <summary>A state override on a protocol verifier's address, balance or code alike, leaves its claims evaluated
    /// natively: the verifier is no precompile an override could disable.</summary>
    [Test]
    public void Execute_StateOverrideOnAProtocolVerifier_KeepsItsProofFrameValid([Values] bool withCode, [Values] bool retainNative)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        OverridableCodeInfoRepository repository = new(new EthereumCodeInfoRepository(_stateProvider), _stateProvider,
            precompileOverridePolicy: new PrecompileOverridePolicy(disableOnAccountOverride: !retainNative));
        AccountOverride verifierOverride = withCode
            ? new AccountOverride { Code = Prepare.EvmCode.Op(Instruction.STOP).Done }
            : new AccountOverride { Balance = 1 };
        _stateProvider.ApplyStateOverridesNoCommit(repository,
            new Dictionary<Address, AccountOverride> { [Eip8141Constants.Secp256k1VerifierAddress] = verifierOverride }, Spec);
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, fill: 7), SelfVerifyFrame());

        TransactionResult result = Process(BuildProcessor(_stateProvider, repository), tx);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
    }

    /// <summary>A repository whose precompile, unlike the spec's, has been moved to another address.</summary>
    private OverridableCodeInfoRepository MovedPrecompile(Address precompile, Address movedTo)
    {
        OverridableCodeInfoRepository repository = new(new EthereumCodeInfoRepository(_stateProvider), _stateProvider);
        repository.MovePrecompile(Spec, precompile, movedTo);
        return repository;
    }

    private sealed class FrameReceiptTracer : CallOutputTracer, IFrameTxReceiptTracer
    {
        public TxFrameReceipt[]? FrameReceipts { get; private set; }

        public void ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts) => FrameReceipts = frameReceipts;
    }

    /// <summary>Difference in frame gas between two <c>DEFAULT</c> frames, isolating their entry charges.</summary>
    /// <remarks>Both transactions also run a memory-expanding frame, so the execution side outweighs the calldata floor.</remarks>
    private long EntryGasDelta(Address target, Address baseline)
    {
        Address floorClearing = TestItem.Addresses[64];
        DeployContract(floorClearing, Prepare.EvmCode.PushData(0xFFFF).Op(Instruction.MLOAD).Op(Instruction.POP).Op(Instruction.STOP).Done);

        CallOutputTracer targetTracer = new();
        Assert.That(Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: floorClearing), Frame(FrameMode.Default, target: target)),
            tracer: targetTracer).TransactionExecuted, Is.True);

        CallOutputTracer baselineTracer = new();
        Assert.That(Process(FrameTx(nonce: 1, SelfVerifyFrame(), Frame(FrameMode.Default, target: floorClearing), Frame(FrameMode.Default, target: baseline)),
            tracer: baselineTracer).TransactionExecuted, Is.True);

        return (long)targetTracer.GasSpent - (long)baselineTracer.GasSpent;
    }

    /// <summary>A processor over a <see cref="TracedAccessWorldState"/> that generates a block access list.</summary>
    /// <param name="parallel">True serves storage reads from the recorded change, as a validating node does.</param>
    private (EthereumTransactionProcessor Processor, TracedAccessWorldState State) TracedProcessor(bool parallel = false)
    {
        TracedAccessWorldState tracedState = new(_stateProvider, parallel);
        tracedState.SetGeneratingBlockAccessList(new BlockAccessListAtIndex());
        return (BuildProcessor(tracedState, new EthereumCodeInfoRepository(tracedState)), tracedState);
    }

    private EthereumTransactionProcessor BuildProcessor(IWorldState state, ICodeInfoRepository repository) =>
        new(BlobBaseFeeCalculator.Instance, _specProvider, state,
            new EthereumVirtualMachine(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance),
            repository, LimboLogs.Instance);

    private TransactionResult Process(Transaction tx, UInt256 baseFeePerGas = default, ITxTracer? tracer = null, ulong? slotNumber = null) =>
        Process(_transactionProcessor, tx, baseFeePerGas, tracer, slotNumber);

    private TransactionResult Process(ITransactionProcessor processor, Transaction tx, UInt256 baseFeePerGas = default,
        ITxTracer? tracer = null, ulong? slotNumber = null)
    {
        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(baseFeePerGas)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithSlotNumber(slotNumber)
            .WithGasLimit(30_000_000).TestObject;
        return processor.Execute(tx, new BlockExecutionContext(block.Header, Spec), tracer ?? NullTxTracer.Instance);
    }

    private TransactionResult CallAndRestore(Transaction tx, ITxTracer? tracer = null)
    {
        Block block = Build.A.Block.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        return _transactionProcessor.CallAndRestore(tx, new BlockExecutionContext(block.Header, Spec), tracer ?? NullTxTracer.Instance);
    }

    private TransactionResult SimulateValidationPrefix(Transaction tx) => SimulateValidationPrefix(_transactionProcessor, tx);

    private TransactionResult SimulateValidationPrefix(ITransactionProcessor processor, Transaction tx)
    {
        Block block = Build.A.Block.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
        return processor.Process(tx, NullTxTracer.Instance, ExecutionOptions.FrameValidationPrefixOnly);
    }

    private TransactionResult ProcessWithBlobHeader(Transaction tx, ulong excessBlobGas, UInt256 baseFeePerGas = default, ITxTracer? tracer = null)
    {
        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(baseFeePerGas)
            .WithBeneficiary(Beneficiary)
            .WithExcessBlobGas(excessBlobGas)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        return _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), tracer ?? NullTxTracer.Instance);
    }

    private UInt256 FeePerBlobGas(ulong excessBlobGas)
    {
        BlockHeader header = Build.A.BlockHeader.WithExcessBlobGas(excessBlobGas).TestObject;
        BlobGasCalculator.TryCalculateFeePerBlobGas(header, Spec.BlobBaseFeeUpdateFraction, out UInt256 feePerBlobGas);
        return feePerBlobGas;
    }

    private UInt256 ExpectedBlobFee(ulong excessBlobGas, int blobCount) =>
        FeePerBlobGas(excessBlobGas) * BlobGasCalculator.CalculateBlobGas(blobCount);

    private void DeploySmartSender(byte[] code) => DeployContract(Sender, code, 1.Ether);

    private void DeployContract(Address address, byte[] code, UInt256 balance = default)
    {
        _stateProvider.CreateAccount(address, balance);
        _stateProvider.InsertCode(address, code, Spec);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
    }

    private UInt256 StorageAt(in StorageCell cell)
    {
        _stateProvider.Get(in cell, out UInt256 value);
        return value;
    }

    private void AssertStorage(Address address, int slot, UInt256 expected, string? message = null)
    {
        UInt256 actual = StorageAt(new StorageCell(address, (UInt256)slot));
        Assert.That(actual, Is.EqualTo(expected), message ?? $"storage slot {slot} of {address}");
    }

    [Test]
    public void Execute_KeyedNonce_ConsumesEverySelectedKeyAndChargesFirstUse()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        UInt256[] keys = [1, 7];

        Transaction firstUse = FrameTx(nonce: 0, KeyedSelfVerifyFrame(keys.Length));
        firstUse.NonceKeys = keys;
        CallOutputTracer firstUseTracer = new();
        TransactionResult result = Process(firstUse, tracer: firstUseTracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetNonce(Sender), Is.Zero,
                "a keyed transaction must not advance the account nonce");
        }
        foreach (UInt256 key in keys)
        {
            Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, key)),
                Is.EqualTo(UInt256.One));
        }

        Transaction reuse = FrameTx(nonce: 1, SelfVerifyFrame());
        reuse.NonceKeys = keys;
        CallOutputTracer reuseTracer = new();

        Assert.That(Process(reuse, tracer: reuseTracer).TransactionExecuted, Is.True);
        FrameTxValidation.TryCalculateGasBudget(reuse, Spec, out _, out ulong reuseFloor, out _);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reuseTracer.GasSpent, Is.EqualTo(reuseFloor));
            Assert.That(firstUseTracer.GasSpent, Is.GreaterThan(reuseTracer.GasSpent));
        }
    }

    // The sequence is per key, so every selected key must currently sit at nonce_seq.
    [TestCase(0UL, 1UL, false, TestName = "a nonce sequence behind a consumed key is too low")]
    [TestCase(1UL, 1UL, true, TestName = "a nonce sequence matching every selected key executes")]
    [TestCase(2UL, 1UL, false, TestName = "a nonce sequence ahead of an unconsumed key is too high")]
    public void Execute_KeyedNonce_RequiresEverySelectedKeyAtTheSequence(ulong nonceSeq, ulong consumedSeq, bool expectedExecuted)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        UInt256[] keys = [1, 7];
        KeyedNonceManager.ConsumeNonceSet(_stateProvider, Sender, keys, consumedSeq - 1);
        _stateProvider.Commit(Spec);

        Transaction tx = FrameTx(nonceSeq, SelfVerifyFrame());
        tx.NonceKeys = keys;

        Assert.That(Process(tx).TransactionExecuted, Is.EqualTo(expectedExecuted));
    }

    [TestCase(4UL, TransactionResult.ErrorType.TransactionNonceTooLow, "nonce too low", TestName = "a later key ahead of the sequence reports too low")]
    [TestCase(0UL, TransactionResult.ErrorType.TransactionNonceTooHigh, "nonce too high", TestName = "a later key behind the sequence reports too high")]
    public void Execute_KeyedNonce_ReportsTheFirstMismatchedKey(ulong laterKeySeq, TransactionResult.ErrorType expectedError, string expectedDetail)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        KeyedNonceManager.ConsumeNonceSet(_stateProvider, Sender, [(UInt256)1], nonceSeq: 2);
        if (laterKeySeq > 0)
        {
            KeyedNonceManager.ConsumeNonceSet(_stateProvider, Sender, [(UInt256)7], laterKeySeq - 1);
        }

        _stateProvider.Commit(Spec);

        Transaction tx = FrameTx(nonce: 3, SelfVerifyFrame());
        tx.NonceKeys = [1, 7];

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.EqualTo(expectedError));
            Assert.That(result.ErrorDescription, Does.Contain(expectedDetail));
        }
    }

    [Test]
    public void Execute_KeyedNonce_RecordsTheNonceManagerSlotInBal()
    {
        // EIP-7928: a keyed nonce lives in NONCE_MANAGER storage, so an omitted slot makes a parallel
        // validator reject a block every sequential node accepts.
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        UInt256[] keys = [1, 7];
        Transaction tx = FrameTx(nonce: 0, KeyedSelfVerifyFrame(keys.Length));
        tx.NonceKeys = keys;

        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        TransactionResult result = tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance);

        Assert.That(result.TransactionExecuted, Is.True);
        AccountChangesAtIndex? managerChanges = tracedState.GetGeneratingBlockAccessList()!
            .GetAccountChanges(Eip8250Constants.NonceManagerAddress);
        Assert.That(managerChanges, Is.Not.Null, "the nonce manager is accessed and recorded in the BAL");
        using (Assert.EnterMultipleScope())
        {
            foreach (UInt256 key in keys)
            {
                Assert.That(managerChanges!.HasStorageChange(KeyedNonceManager.StorageSlot(Sender, key).Index), Is.True,
                    $"the slot consumed for key {key} must be in the BAL");
            }

            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(0UL), "a keyed set leaves the account nonce alone");
        }
    }

    /// <remarks><c>eth_call</c> replaces the supplied nonce with the account nonce, unrelated to a keyed
    /// sequence, so the check must follow <c>SkipValidation</c> as the account-nonce path does.</remarks>
    [Test]
    public void CallAndRestore_KeyedNonceOutOfSequence_IsStillSimulated()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction executed = FrameTx(nonce: 5, SelfVerifyFrame());
        executed.NonceKeys = [7];
        Transaction simulated = FrameTx(nonce: 5, KeyedSelfVerifyFrame(freshKeyCount: 1));
        simulated.NonceKeys = [7];

#pragma warning disable NUnit2045 // Check the execution result before running the next transaction.
        Assert.That(Process(executed).TransactionExecuted, Is.False, "key 7 sits at sequence 0, so the set is not consumable");
#pragma warning restore NUnit2045
        Assert.That(CallAndRestore(simulated).TransactionExecuted, Is.True);
    }

    /// <remarks>Only the state half of the check may follow <c>SkipValidation</c>: the RPC view caps nothing,
    /// so an oversized set would reach fixed-size buffers that assume a well-formed one. The in-pool prefix
    /// simulator is the other such entry point, and <c>TXPARAM 0x0E</c> hashes the set into one of those buffers.</remarks>
    [TestCase(false, TestName = "CallAndRestore_KeyedNonceSetOverTheLimit_IsMalformedNotThrown")]
    [TestCase(true, TestName = "SimulateValidationPrefix_KeyedNonceSetOverTheLimit_IsMalformedNotThrown")]
    public void KeyedNonceSetOverTheLimit_IsMalformedNotThrown(bool validationPrefixOnly)
    {
        DeploySmartSender([
            .. Prepare.EvmCode.PushData(0x0E).Op(Instruction.TXPARAM).Op(Instruction.POP).Done,
            .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)]);
        // Full-width and strictly increasing, so the length is the only thing that is wrong with the set.
        UInt256[] keys = new UInt256[Eip8250Constants.MaxNonceKeys + 1];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = UInt256.MaxValue - (UInt256)(keys.Length - 1 - i);
        }

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());
        tx.NonceKeys = keys;

        TransactionResult result = validationPrefixOnly ? SimulateValidationPrefix(tx) : CallAndRestore(tx);

        Assert.That(result.ErrorDescription, Is.EqualTo("frame transaction nonce key set is not well-formed"));
    }

    // The property the set semantics exist for: one advanced key makes the whole set unusable.
    [Test]
    public void Execute_KeyedNonce_PartiallyAdvancedSetIsNotReplayable()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        KeyedNonceManager.ConsumeNonceSet(_stateProvider, Sender, [(UInt256)1], nonceSeq: 0);
        _stateProvider.Commit(Spec);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());
        tx.NonceKeys = [1, 7];

        Assert.That(Process(tx).TransactionExecuted, Is.False,
            "key 1 is at sequence 1 while key 7 is still at 0, so no sequence satisfies the set");
    }

    [Test]
    public void Execute_KeyedNonce_SingleUseSetIsSpentOnce()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        UInt256[] keys = [0, 7];

        Transaction first = FrameTx(nonce: Eip8250Constants.MaxNonceSeq, KeyedSelfVerifyFrame(keys.Length));
        first.NonceKeys = keys;
        Assert.That(Process(first).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, keys[0])), Is.EqualTo((UInt256)Eip8250Constants.MaxNonceSeq));
            Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, keys[1])), Is.EqualTo((UInt256)Eip8250Constants.MaxNonceSeq));
            Assert.That(_stateProvider.GetNonce(Sender), Is.Zero);
        }

        Transaction replay = FrameTx(nonce: Eip8250Constants.MaxNonceSeq, KeyedSelfVerifyFrame(keys.Length));
        replay.NonceKeys = keys;
        Assert.That(Process(replay).Error, Is.EqualTo(TransactionResult.ErrorType.TransactionNonceTooLow));
    }

    [Test]
    public void Execute_KeyedNonce_EmptySetBehavesAsTheAccountNonce()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction keyed = FrameTx(nonce: 0, SelfVerifyFrame());
        keyed.NonceKeys = [];

        FrameReceiptTracer keyedTracer = new();
#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(keyed, tracer: keyedTracer).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045
        Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(1UL));

        FrameReceiptTracer plainTracer = new();
        Assert.That(Process(FrameTx(nonce: 1, SelfVerifyFrame()), tracer: plainTracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(keyedTracer.FrameReceipts![0].StateGasUsed, Is.Zero, "the empty set owes no first-use charge");
            Assert.That(keyedTracer.FrameReceipts![0].ExecutionGasUsed,
                Is.EqualTo(plainTracer.FrameReceipts![0].ExecutionGasUsed),
                "the empty set approves exactly as the absent set does");
        }
    }

    // A payment approval's effects are journaled outside the atomic-batch snapshot, so an approval taken
    // before a batch survives that batch unrolling.
    [Test]
    public void Execute_AtomicBatch_KeyedPaymentApprovalBeforeFailedBatch_SurvivesTheUnroll()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        UInt256[] keys = [1, 7];

        Transaction tx = FrameTx(nonce: 0,
            KeyedSelfVerifyFrame(keys.Length),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Recipient),
            Frame(FrameMode.Sender, target: Recipient));
        tx.NonceKeys = keys;

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, "the payer approved before the batch survives its unroll");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetNonce(Sender), Is.Zero, "a keyed transaction leaves the account nonce alone");
            foreach (UInt256 key in keys)
            {
                Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, key)),
                    Is.EqualTo(UInt256.One), "the nonce set stays consumed");
            }
        }
    }

    [Test]
    public void Execute_AtomicBatch_AfterAnEarlierFrameWroteTransientStorage_Unrolls()
    {
        Address batched = TestItem.AddressD;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.TSTORE)
            .PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(batched, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: batched),
            Frame(FrameMode.Sender, target: Recipient));

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(tx, tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True, "a batch unrolling over an earlier frame's transient write stays valid");
        using (Assert.EnterMultipleScope())
        {
            AssertStorage(Observer, 0, UInt256.One, "the frame before the batch keeps the write it committed");
            AssertStorage(batched, 0, UInt256.Zero, "the unroll discards the write the batch's first frame committed");
            // Without this the zero above is satisfied by a frame that never ran, so the unroll goes unpinned.
            Assert.That(tracer.FrameReceipts![2].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess),
                "the batch's first frame has to have committed the write the unroll then discards");
            Assert.That(tracer.FrameReceipts![3].Status, Is.EqualTo(TxFrameReceipt.StatusFailure),
                "the terminal frame has to fail for the batch to unroll at all");
        }
    }

    // Both entry points snapshot the whole transaction on the far side of the frame loop's per-frame
    // discard, so a journal left dirty at entry would make restoring to either snapshot throw.
    [Test]
    public void ExecuteAndSimulatePrefix_WithTransientStorageLeftAtEntry_RestoreRatherThanThrowing()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Op(Instruction.STOP).Done);

        _stateProvider.SetTransientState(new StorageCell(Observer, UInt256.Zero), UInt256.One);
        TransactionResult rejected = Process(FrameTx(nonce: 0,
            Frame(FrameMode.Default, target: Observer),
            Frame(FrameMode.Sender, target: Observer)));

        _stateProvider.SetTransientState(new StorageCell(Observer, UInt256.Zero), UInt256.One);
        TransactionResult simulated = SimulateValidationPrefix(FrameTx(nonce: 0, SelfVerifyFrame()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejected.ErrorDescription, Does.Contain("SENDER frame before execution approval"),
                "the rejection has to surface as itself, not as a restore failure");
            Assert.That(simulated.TransactionExecuted, Is.True,
                "the prefix simulation restores its own snapshot in a finally");
        }
    }

    [Test]
    public void Execute_AssertFrameRevert_AfterThePayingFrameWroteTransientStorage_UnwindsTheBody()
    {
        DeploySmartSender(
        [
            .. Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.TSTORE).Done,
            .. ApproveCode(FrameFlags.ApproveExecutionAndPayment),
        ]);
        DeployContract(Observer, Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Transaction tx = FrameTx(nonce: 0,
            Frame(FrameMode.Default, flags: FrameFlags.ApproveExecutionAndPayment),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Assert, target: Recipient));

        TransactionResult result = Process(tx);

        Assert.That(result.TransactionExecuted, Is.True, "an ASSERT revert must not invalidate the transaction");
        AssertStorage(Observer, 0, UInt256.Zero, "the failed assertion discards the body");
    }

    // A key's slot exists after its first use, so only that use grows the state.
    [Test]
    public void Execute_KeyedNonce_DefaultCodeApproval_ChargesFirstUseOnlyOnce()
    {
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        UInt256[] keys = [1, 7];
        TxFrame verify = new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null,
            executionGasLimit: 200_000, (ulong)(keys.Length * GasCostOf.SSetState), UInt256.Zero, default);

        FrameReceiptTracer firstUseTracer = new();
        Assert.That(Process(SelfSignedSelfVerifyTx(nonce: 0, keys, verify), tracer: firstUseTracer).TransactionExecuted, Is.True);

        Transaction reuse = SelfSignedSelfVerifyTx(nonce: 1, keys, verify);
        FrameReceiptTracer reuseTracer = new();
        Assert.That(Process(reuse, tracer: reuseTracer).TransactionExecuted, Is.True);
        FrameTxValidation.TryCalculateGasBudget(reuse, Spec, out _, out ulong reuseFloor, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstUseTracer.FrameReceipts![1].StateGasUsed,
                Is.EqualTo((ulong)(keys.Length * GasCostOf.SSetState)));
            Assert.That(reuseTracer.FrameReceipts![1].StateGasUsed, Is.Zero, "the slots already exist");
            Assert.That(reuseTracer.GasSpent, Is.EqualTo(reuseFloor),
                "a reused key adds no frame gas, so the transaction owes only its floor");
            foreach (UInt256 key in keys)
            {
                Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, key)),
                    Is.EqualTo((UInt256)2), $"key {key} advanced once per transaction");
            }
        }
    }

    // EIP-8250: a fresh key writes a NONCE_MANAGER slot, so the approving frame owes one storage-set
    // state charge per fresh key. An execution budget under the frame's state charge still approves.
    [TestCase(true, TestName = "Execute_KeyedNonce_FirstUseIsStateGas_ApproveOpcode")]
    [TestCase(false, TestName = "Execute_KeyedNonce_FirstUseIsStateGas_DefaultCode")]
    public void Execute_KeyedNonce_FirstUseIsChargedAsStateGas(bool approveOpcode)
    {
        UInt256[] keys = [1, 7];
        ulong nonceStateGas = (ulong)keys.Length * (ulong)GasCostOf.SSetState;
        DeployKeyedNonceSender(approveOpcode);

        FrameReceiptTracer tracer = new();
        TransactionResult result = Process(KeyedNonceTx(approveOpcode, nonce: 0, keys, executionGasLimit: 30_000, stateGasLimit: nonceStateGas), tracer: tracer);

        // The identical transaction over the now-used keys isolates the execution gas the charge must not touch.
        FrameReceiptTracer reuseTracer = new();
        Assert.That(Process(KeyedNonceTx(approveOpcode, nonce: 1, keys, executionGasLimit: 30_000, stateGasLimit: nonceStateGas),
            tracer: reuseTracer).TransactionExecuted, Is.True);

        // The default-code layout leads with the sender's proof frame.
        int verifyIndex = approveOpcode ? 0 : 1;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, "the state dimension covers the fresh slots");
            Assert.That(tracer.FrameReceipts![verifyIndex].StateGasUsed, Is.EqualTo(nonceStateGas),
                "the approving frame's receipt carries the whole charge in the state dimension");
            Assert.That(reuseTracer.FrameReceipts![verifyIndex].StateGasUsed, Is.Zero, "the slots already exist");
            Assert.That(tracer.FrameReceipts![verifyIndex].ExecutionGasUsed,
                Is.EqualTo(reuseTracer.FrameReceipts![verifyIndex].ExecutionGasUsed),
                "EIP-8250: the charge does not consume execution gas, so no part of it leaks into that dimension");
            foreach (UInt256 key in keys)
            {
                Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, key)),
                    Is.EqualTo((UInt256)2), $"key {key} was consumed by both transactions");
            }
        }
    }

    // The exact boundary: one gas short of the state charge halts the approving frame, and no part of the
    // approval — the nonce consumption included — survives.
    [TestCase(true, TestName = "Execute_KeyedNonce_StarvedOfStateGas_ApproveOpcode")]
    [TestCase(false, TestName = "Execute_KeyedNonce_StarvedOfStateGas_DefaultCode")]
    public void Execute_KeyedNonce_FirstUseBelowTheStateCharge_ApprovesNothing(bool approveOpcode)
    {
        UInt256[] keys = [1, 7];
        ulong nonceStateGas = (ulong)keys.Length * (ulong)GasCostOf.SSetState;
        DeployKeyedNonceSender(approveOpcode);

        TransactionResult result = Process(KeyedNonceTx(approveOpcode, nonce: 0, keys, executionGasLimit: 200_000, stateGasLimit: nonceStateGas - 1));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False,
                "an execution surplus cannot pay for the slots the approval creates");
            foreach (UInt256 key in keys)
            {
                Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, key)),
                    Is.EqualTo(UInt256.Zero), $"key {key} stays unconsumed");
            }
        }
    }

    // EIP-8250: once the approving frame succeeds a later frame's failure must not revert the consumption,
    // so the state gas it was priced at cannot be given back with the body either.
    [Test]
    public void Execute_KeyedNonce_FirstUseSurvivesAFailedAssertFrame()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        UInt256[] keys = [1, 7];

        Transaction tx = FrameTx(nonce: 0,
            KeyedSelfVerifyFrame(keys.Length),
            Frame(FrameMode.Assert, target: Recipient));
        tx.NonceKeys = keys;

        FrameReceiptTracer tracer = new();
        Assert.That(Process(tx, tracer: tracer).TransactionExecuted, Is.True);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.FrameReceipts![0].StateGasUsed,
                Is.EqualTo((ulong)(keys.Length * GasCostOf.SSetState)),
                "the assertion rewinds the body down to the prefix, which the charge sits inside");
            foreach (UInt256 key in keys)
            {
                Assert.That(StorageAt(KeyedNonceManager.StorageSlot(Sender, key)),
                    Is.EqualTo(UInt256.One), $"key {key} stays consumed, so its slot stays paid for");
            }
        }
    }

    /// <summary>Gives <see cref="Sender"/> the code the chosen approval path needs: the <c>APPROVE</c>
    /// contract, or none at all so the default code runs.</summary>
    private void DeployKeyedNonceSender(bool approveOpcode) =>
        DeployContract(Sender, approveOpcode ? ApproveCode(FrameFlags.ApproveExecutionAndPayment) : [], 1.Ether);

    /// <summary>A single-VERIFY-frame keyed-nonce transaction approved either by <c>APPROVE</c> or, from a
    /// codeless sender, by the default code, so one case body covers both approval paths.</summary>
    private static Transaction KeyedNonceTx(bool approveOpcode, ulong nonce, UInt256[] keys, ulong executionGasLimit, ulong stateGasLimit)
    {
        TxFrame verify = new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null,
            executionGasLimit, stateGasLimit, UInt256.Zero, default);

        if (!approveOpcode) return SelfSignedSelfVerifyTx(nonce, keys, verify);

        Transaction tx = FrameTx(nonce, verify);
        tx.NonceKeys = keys;
        return tx;
    }

    /// <summary>A codeless-sender self-verify transaction: the sender's secp256k1 proof frame over the canonical signature
    /// hash, then the default-code VERIFY frame naming it.</summary>
    private static Transaction SelfSignedSelfVerifyTx(ulong nonce, UInt256[]? nonceKeys = null, TxFrame? verifyFrame = null)
    {
        Transaction tx = FrameTx(nonce, FrameTxTestFrames.Secp256k1Proof(Sender), verifyFrame ?? DefaultCodeVerifyFrame());
        tx.NonceKeys = nonceKeys;
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
        return tx;
    }

    /// <summary>Leads <paramref name="frames"/> with a secp256k1 proof frame by <paramref name="key"/> over the canonical
    /// signature hash, and signs it.</summary>
    private static Transaction ProvedFrameTx(ulong nonce, PrivateKey key, params TxFrame[] frames)
    {
        Transaction tx = FrameTx(nonce, [FrameTxTestFrames.Secp256k1Proof(key.Address), .. frames]);
        FrameTxTestFrames.SignSecp256k1(tx, key);
        return tx;
    }

    /// <summary>A VERIFY frame for a codeless target, whose default code approves on the target's secp256k1 claim over the
    /// canonical signature hash.</summary>
    private static TxFrame DefaultCodeVerifyFrame(FrameFlags flags = FrameFlags.ApproveExecutionAndPayment, Address? target = null) =>
        new(FrameMode.Verify, flags, target, gasLimit: 200_000, UInt256.Zero, default);

    // An unchecked increment wraps the account nonce to zero, replaying every prior transaction. Only
    // the pre-8250 envelope reaches payment approval at the ceiling.
    [Test]
    public void Execute_PaymentApprovalAtTheNonceCeiling_PerformsNoApprovalEffects()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        _stateProvider.SetNonce(Sender, Eip8250Constants.MaxNonceSeq);
        _stateProvider.Commit(Spec);
        UInt256 balanceBefore = _stateProvider.GetBalance(Sender);

        Transaction tx = FrameTx(nonce: Eip8250Constants.MaxNonceSeq, SelfVerifyFrame());

        Assert.That(Process(tx).TransactionExecuted, Is.False, "no payer approved");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(Eip8250Constants.MaxNonceSeq));
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo(balanceBefore), "max cost was not collected");
        }

        Transaction keyed = FrameTx(nonce: Eip8250Constants.MaxNonceSeq, SelfVerifyFrame());
        keyed.NonceKeys = [];
        Assert.That(Process(keyed).Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
    }

    // The EIP-8141 envelope answers as the empty key set, so verifier code reads one shape for both.
    [TestCase(0x0D, false, ExpectedResult = 0UL, TestName = "Execute_TxParam_NonceKeyCount_WithoutKeys")]
    [TestCase(0x0D, true, ExpectedResult = 2UL, TestName = "Execute_TxParam_NonceKeyCount_WithKeys")]
    [TestCase(0x0F, false, ExpectedResult = 0UL, TestName = "Execute_TxParam_FirstNonceKey_WithoutKeys")]
    [TestCase(0x0F, true, ExpectedResult = 3UL, TestName = "Execute_TxParam_FirstNonceKey_WithKeys")]
    public ulong Execute_TxParam_ReadsTheNonceKeySet(int param, bool keyed)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData((UInt256)param).Op(Instruction.TXPARAM).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0, keyed ? KeyedSelfVerifyFrame(freshKeyCount: 2) : SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer));
        if (keyed) tx.NonceKeys = [3, 9];

        Assert.That(Process(tx).TransactionExecuted, Is.True);
        return (ulong)StorageAt(new StorageCell(Observer, 0));
    }

    // Authenticating only the first key would accept a set an attacker extended with keys approval
    // consumes; the non-keyed envelope answers as the empty set, so both shapes are pinned.
    [TestCase(false, TestName = "Execute_TxParam_NonceKeysHash_WithoutKeys")]
    [TestCase(true, TestName = "Execute_TxParam_NonceKeysHash_CommitsToEveryKey")]
    public void Execute_TxParam_NonceKeysHash_IsTheHashOfTheAnsweredKeySet(bool keyed)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0x0E).Op(Instruction.TXPARAM).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);

        UInt256[] keys = keyed ? [3, 9] : [];
        Transaction tx = FrameTx(nonce: 0, keyed ? KeyedSelfVerifyFrame(keys.Length) : SelfVerifyFrame(),
            Frame(FrameMode.Default, target: Observer));
        if (keyed) tx.NonceKeys = keys;

        Assert.That(Process(tx).TransactionExecuted, Is.True);
        Span<byte> preimage = stackalloc byte[(keys.Length + 1) * 32];
        ((UInt256)keys.Length).ToBigEndian(preimage[..32]);
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i].ToBigEndian(preimage.Slice(32 * (i + 1), 32));
        }

        AssertStorage(Observer, 0, new UInt256(ValueKeccak.Compute(preimage).Bytes, isBigEndian: true));
    }

    // Payment approval moves the account nonce; the read must still report the admitted value.
    [Test]
    public void Execute_TxParam_LegacyNonce_IsTheValueObservedBeforeAnyFrameRan()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        _stateProvider.IncrementNonce(Sender);
        _stateProvider.Commit(Spec);
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0x0C).Op(Instruction.TXPARAM).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 1, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

#pragma warning disable NUnit2045 // Transaction execution must succeed before inspecting its output or performing the next execution.
        Assert.That(Process(tx).TransactionExecuted, Is.True);
#pragma warning restore NUnit2045
        Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(2UL), "payment approval moved the account nonce");
        AssertStorage(Observer, 0, (UInt256)1);
    }

    // Sentinel-based: index 0x0F answers 0 without keys, which a halted frame also leaves.
    [TestCase(true, ExpectedResult = 0UL, TestName = "Execute_NonceIntrospectionBeforeTheFork_Halts")]
    [TestCase(false, ExpectedResult = 1UL, TestName = "Execute_NonceIntrospectionAfterTheFork_Reads")]
    public ulong Execute_NonceIntrospection_IsGatedOnTheFork(bool beforeTheFork)
    {
        _spec.IsEip8250Enabled = !beforeTheFork;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0x0F).Op(Instruction.TXPARAM).Op(Instruction.POP)
            .PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

        Assert.That(Process(tx).TransactionExecuted, Is.True);
        return (ulong)StorageAt(new StorageCell(Observer, 0));
    }

    [TestCase(0x0E, true, ExpectedResult = 1UL, TestName = "Execute_TxParam_NonceKeysHashIndex_ReadsWithRecentRootsActive")]
    [TestCase(0x0E, false, ExpectedResult = 0UL, TestName = "Execute_TxParam_NonceKeysHashIndex_HaltsWithOnlyRecentRootsActive")]
    [TestCase(0x11, true, ExpectedResult = 0UL, TestName = "Execute_TxParam_PastTheWideSigHash_Halts")]
    public ulong Execute_TxParam_IndicesEndAtTheFirstNonceKey(int param, bool eip8250)
    {
        _spec.IsEip8250Enabled = eip8250;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData((UInt256)param).Op(Instruction.TXPARAM).Op(Instruction.POP)
            .PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

        Assert.That(Process(tx, slotNumber: HeadSlot).TransactionExecuted, Is.True);
        return (ulong)StorageAt(new StorageCell(Observer, 0));
    }

    private static UInt256 AddressAsWord(Address address) => new(address.Bytes, isBigEndian: true);

    /// <summary>Runs <paramref name="tx"/>, its last frame the observer, and checks the observer ran to the end and stored
    /// <paramref name="expected"/> in slot 0, so a zero from a miss is told from a halt.</summary>
    private void AssertObserverStored(Transaction tx, int expected)
    {
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.FrameReceipts![^1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess));
        }

        AssertStorage(Observer, 0, (UInt256)expected);
    }

    /// <summary>Writes the claim <c>0x2020 || key || msg</c> to memory at <paramref name="offset"/>, <c>msg</c> taken from the
    /// stack top, and runs <c>HASCLAIM(verifier, offset, 66)</c>.</summary>
    private static Prepare TestClaimInMemory(Prepare pushMsg, UInt256 key, UInt256 verifier, int offset = 0) => pushMsg
        .PushData(offset + TxFrame.ClaimHeaderLength + TxFrame.MinClaimFieldLength).Op(Instruction.MSTORE)
        .PushData(key).PushData(offset + TxFrame.ClaimHeaderLength).Op(Instruction.MSTORE)
        .PushData(TxFrame.MinClaimFieldLength).PushData(offset).Op(Instruction.MSTORE8)
        .PushData(TxFrame.MinClaimFieldLength).PushData(offset + 1).Op(Instruction.MSTORE8)
        .PushData(TxFrame.MinClaimLength).PushData(offset).PushData(verifier).Op(Instruction.HASCLAIM);

    private static byte[] ApproveCode(FrameFlags scope) =>
        // APPROVE stack order (top to bottom): offset, length, scope.
        Prepare.EvmCode.PushData((byte)scope).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;

    /// <summary>Runs <paramref name="whenTrue"/> if the stack top is non-zero, otherwise <paramref name="whenFalse"/>,
    /// which must terminate rather than fall through.</summary>
    private static byte[] BranchOnStackTop(byte[] condition, byte[] whenTrue, byte[] whenFalse)
    {
        byte destination = checked((byte)(condition.Length + 3 + whenFalse.Length));
        return
        [
            .. condition, (byte)Instruction.PUSH1, destination, (byte)Instruction.JUMPI,
            .. whenFalse, (byte)Instruction.JUMPDEST, .. whenTrue,
        ];
    }

    /// <summary>Approves when called with data, and otherwise calls <paramref name="helper"/> and ignores its outcome.</summary>
    private static byte[] ApproveWhenReentered(Address helper) =>
        BranchOnStackTop(
            Prepare.EvmCode.Op(Instruction.CALLDATASIZE).Done,
            ApproveCode(FrameFlags.ApproveExecutionAndPayment),
            Prepare.EvmCode.Call(helper, 100_000).Op(Instruction.POP).Op(Instruction.STOP).Done);

    private static byte[] ApprovesThroughSenderThenReverts() =>
        Prepare.EvmCode.CallWithInput(Sender, 60_000, [1]).Op(Instruction.POP).Revert(0, 0).Done;

    /// <summary>Approves the scope named by the calldata length when re-entered, and otherwise approves
    /// execution, has <paramref name="helper"/> discard a payment approval, then approves payment again.</summary>
    private static byte[] RetriesPaymentApprovalAfterDiscard(Address helper) =>
        BranchOnStackTop(
            Prepare.EvmCode.Op(Instruction.CALLDATASIZE).Done,
            // APPROVE stack order (top to bottom): offset, length, scope; the scope is the calldata length.
            [(byte)Instruction.CALLDATASIZE, (byte)Instruction.PUSH1, 0, (byte)Instruction.PUSH1, 0, (byte)Instruction.APPROVE],
            Prepare.EvmCode
                .CallWithInput(Sender, 40_000, [1, 1]).Op(Instruction.POP)
                .Call(helper, 60_000).Op(Instruction.POP)
                .CallWithInput(Sender, 40_000, [1]).Op(Instruction.POP)
                .Op(Instruction.STOP).Done);

    private static byte[] ApprovesPaymentThroughSenderThenReverts() =>
        Prepare.EvmCode.CallWithInput(Sender, 30_000, [1]).Op(Instruction.POP).Revert(0, 0).Done;

    /// <summary>Approves in a nested self-call, then fails unless that call already collected <c>max_cost</c>.</summary>
    /// <remarks>The nested call returns nothing, so copying one byte of its return data halts the frame
    /// exceptionally; copying none of it continues.</remarks>
    private static byte[] ApproveInNestedCallThenRequireCharged() =>
        BranchOnStackTop(
            Prepare.EvmCode.Op(Instruction.CALLDATASIZE).Done,
            ApproveCode(FrameFlags.ApproveExecutionAndPayment),
            Prepare.EvmCode
                .CallWithInput(Sender, 100_000, [1]).Op(Instruction.POP)
                // The balance falls below the funded one only once APPROVE has collected max_cost.
                .PushData(1.Ether)
                .Op(Instruction.ADDRESS).Op(Instruction.BALANCE)
                .Op(Instruction.LT)
                .Op(Instruction.ISZERO)
                .PushData(0).PushData(0)
                .Op(Instruction.RETURNDATACOPY)
                .Op(Instruction.STOP)
                .Done);

    [TestCase(1_000UL, false, 1_001UL, true, TestName = "a committed tuple from the previous slot verifies")]
    [TestCase(1_000UL, false, 9_191UL, true, TestName = "a committed tuple at the edge of the usable window verifies")]
    [TestCase(1_001UL, false, 1_001UL, false, TestName = "a tuple for the current slot is not yet referenceable")]
    [TestCase(1_000UL, false, 9_192UL, false, TestName = "a tuple as old as the ring buffer has expired")]
    [TestCase(1_000UL, true, 1_001UL, false, TestName = "a tuple declaring a different root at a committed slot fails")]
    [TestCase(1_000UL, false, null, false, TestName = "a header carrying no slot number cannot verify a tuple")]
    public void Execute_RecentRootVerifyFrame_IsCheckedAgainstTheCommittedEntry(ulong committedSlot, bool declareOtherRoot, ulong? headSlot, bool expectedExecuted)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        (ValueHash256 sourceId, ulong slot, ValueHash256 root) = CommitReference(committedSlot);

        Transaction tx = FrameTx(nonce: 0,
            RecentRootVerifyFrame((sourceId, slot, declareOtherRoot ? TestItem.KeccakC.ValueHash256 : root)),
            SelfVerifyFrame());

        AssertRecentRootVerification(Process(tx, slotNumber: headSlot), expectedExecuted);
    }

    [TestCase(0, TestName = "empty validation data reverts")]
    [TestCase(71, TestName = "validation data one byte short of a tuple reverts")]
    [TestCase(73, TestName = "validation data one byte past a tuple reverts")]
    [TestCase(64, TestName = "write-length data in a VERIFY frame cannot store")]
    [TestCase((Eip8272Constants.MaxRecentRootReferences + 1) * 72, TestName = "seventeen tuples revert")]
    public void Execute_RecentRootVerifyFrame_MalformedData_InvalidatesTheTransaction(int dataLength)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        (ValueHash256 sourceId, ulong slot, ValueHash256 root) reference = CommitReference(ReferencedSlot);
        byte[] data = new byte[dataLength];
        for (int offset = 0; offset + 72 <= dataLength; offset += 72)
        {
            FrameTxTestFrames.RecentRootTuples(reference).CopyTo(data, offset);
        }

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8272Constants.RecentRootAddress, RecentRootFrameGas, UInt256.Zero, data),
            SelfVerifyFrame());

        AssertRecentRootVerification(Process(tx, slotNumber: HeadSlot), expectedExecuted: false);
    }

    [TestCase(1, TestName = "one duplicated tuple verifies")]
    [TestCase(2, TestName = "two duplicate tuples verify")]
    public void Execute_RecentRootVerifyFrame_DuplicateTuples_Verify(int copies)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        (ValueHash256 SourceId, ulong Slot, ValueHash256 Root) reference = CommitReference(ReferencedSlot);
        (ValueHash256 SourceId, ulong Slot, ValueHash256 Root)[] tuples = new (ValueHash256, ulong, ValueHash256)[copies];
        Array.Fill(tuples, reference);

        Transaction tx = FrameTx(nonce: 0, RecentRootVerifyFrame(tuples), SelfVerifyFrame());

        AssertRecentRootVerification(Process(tx, slotNumber: HeadSlot), expectedExecuted: true);
    }

    [Test]
    public void Execute_RecentRootVerifyFrame_SixteenTuplesWithDistinctColdKeys_Verify()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        (ValueHash256 SourceId, ulong Slot, ValueHash256 Root)[] tuples = new (ValueHash256, ulong, ValueHash256)[Eip8272Constants.MaxRecentRootReferences];
        for (int i = 0; i < tuples.Length; i++)
        {
            tuples[i] = CommitReference(ReferencedSlot - (ulong)i);
        }

        Transaction tx = FrameTx(nonce: 0, RecentRootVerifyFrame(tuples), SelfVerifyFrame());

        AssertRecentRootVerification(Process(tx, slotNumber: HeadSlot), expectedExecuted: true);
    }

    [Test]
    public void Execute_RecentRootVerifyFrame_ExecutionLimitBelowTheColdTargetAccess_InvalidatesTheTransaction()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        (ValueHash256, ulong, ValueHash256) reference = CommitReference(ReferencedSlot);

        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.RecentRootVerify(GasCostOf.ColdAccountAccess, reference),
            SelfVerifyFrame());

        AssertRecentRootVerification(Process(tx, slotNumber: HeadSlot), expectedExecuted: false);
    }

    [Test]
    public void Execute_RecentRootWriteThenVerifyFrame_VerifiesTheRootFromTheNextSlotOnly()
    {
        const ulong writeSlot = 5_000;
        ValueHash256 salt = TestItem.KeccakA.ValueHash256;
        ValueHash256 root = TestItem.KeccakB.ValueHash256;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployRecentRootContract();

        Transaction write = FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Eip8272Constants.RecentRootAddress, data: [.. salt.Bytes, .. root.Bytes]));
        Assert.That(Process(write, slotNumber: writeSlot).TransactionExecuted, Is.True);
        _stateProvider.Commit(Spec);

        (ValueHash256, ulong, ValueHash256) written = (RecentRootStore.SourceId(Sender, salt), writeSlot, root);
        AssertRecentRootVerification(
            Process(FrameTx(nonce: 1, RecentRootVerifyFrame(written), SelfVerifyFrame()), slotNumber: writeSlot),
            expectedExecuted: false);
        AssertRecentRootVerification(
            Process(FrameTx(nonce: 1, RecentRootVerifyFrame(written), SelfVerifyFrame()), slotNumber: writeSlot + 1),
            expectedExecuted: true);
    }

    [Test]
    public void Execute_RecentRootVerifyFrame_RecordsTheContractSlotInBal()
    {
        const ulong committedSlot = 1_000;
        const ulong headSlot = 1_001;
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.InsertCode(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), Spec);
        (ValueHash256 sourceId, ulong slot, ValueHash256 root) = CommitReference(committedSlot);
        _stateProvider.CommitTree(0);

        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();

        Transaction tx = FrameTx(nonce: 0, RecentRootVerifyFrame((sourceId, slot, root)), SelfVerifyFrame());

        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(Beneficiary)
            .WithSlotNumber(headSlot)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        TransactionResult result = tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance);

        Assert.That(result.TransactionExecuted, Is.True);
        AccountChangesAtIndex? recentRoot = tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(Eip8272Constants.RecentRootAddress);
        Assert.That(recentRoot, Is.Not.Null, "the recent root contract is accessed and recorded in the BAL");
        UInt256 slotKey = RecentRootStore.StorageKey(sourceId, committedSlot % Eip8272Constants.RecentRootLength).ToUInt256();
        Assert.That(recentRoot!.StorageReads, Does.Contain(slotKey), "the referenced ring-buffer slot is recorded as a read");
    }

    [Test]
    public void Execute_AssertionForkWithoutKeyedNoncesOrRecentRoots_RunsAssertFrameButRefusesTheOtherEnvelopes()
    {
        _spec.IsEip8250Enabled = false;
        _spec.IsEip8272Enabled = false;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction assertTx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient));
        Transaction keyed = FrameTx(nonce: 1, SelfVerifyFrame());
        keyed.NonceKeys = [(UInt256)7];

        TransactionResult postResult = Process(assertTx);
        TransactionResult keyedResult = Process(keyed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(postResult.TransactionExecuted, Is.True, "the assertion fork must run an ASSERT frame");
            Assert.That(keyedResult.TransactionExecuted, Is.False, "keyed nonces must stay refused before their fork");
            Assert.That(keyedResult.ErrorDescription, Does.Contain(FrameTxValidation.KeyedNoncesNotEnabled));
        }
    }

    private static void AssertRecentRootVerification(TransactionResult result, bool expectedExecuted)
    {
        if (expectedExecuted)
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription ?? result.Error.ToString());
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.Error, Is.EqualTo(TransactionResult.ErrorType.MalformedTransaction));
            Assert.That(result.ErrorDescription, Does.Contain("VERIFY frame reverted"));
        }
    }

    /// <summary>The rollback shapes that keep a frame transaction valid, so the touch must outlive them.</summary>
    public enum RipemdRollback
    {
        FrameRevert,
        BatchUnroll,
        AssertFrameFailure,
        ApprovalFailure,
    }

    // EIP-161 keeps the RIPEMD-160 touch alive for the rest of the transaction, so the empty account is
    // still deleted at commit however the frame that touched it is rolled back.
    [TestCase(RipemdRollback.FrameRevert, TestName = "Execute_FrameRevertsAfterTouchingRipemd_StillDeletesTheEmptyAccount")]
    [TestCase(RipemdRollback.BatchUnroll, TestName = "Execute_BatchUnrollsAfterTouchingRipemd_StillDeletesTheEmptyAccount")]
    [TestCase(RipemdRollback.AssertFrameFailure, TestName = "Execute_AssertFrameFailsAfterTouchingRipemd_StillDeletesTheEmptyAccount")]
    [TestCase(RipemdRollback.ApprovalFailure, TestName = "Execute_ApprovalFailsAfterTouchingRipemd_StillDeletesTheEmptyAccount")]
    public void Execute_FrameTouchingRipemdThenRollingBack_MatchesTheAbsentAccountRoot(RipemdRollback rollback)
    {
        Hash256 touched = RunRipemdTouchScenario(createRipemd: true, rollback);
        Hash256 absent = RunRipemdTouchScenario(createRipemd: false, rollback);

        Assert.That(touched, Is.EqualTo(absent),
            "the rolled-back RIPEMD-160 touch must still delete the empty account");
    }

    /// <summary>
    /// Runs a frame that makes a zero-value call to RIPEMD-160 and is then rolled back by
    /// <paramref name="rollback"/>, and returns the committed state root. With
    /// <paramref name="createRipemd"/> the account starts present and empty.
    /// </summary>
    private Hash256 RunRipemdTouchScenario(bool createRipemd, RipemdRollback rollback)
    {
        Address ripemd = Address.FromNumber(3);
        IWorldState state = TestWorldStateFactory.CreateForTest();
        using IDisposable closer = state.BeginScope(IWorldState.PreGenesis);
        EthereumCodeInfoRepository codeInfoRepository = new(state);
        EthereumVirtualMachine virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        ITransactionProcessor processor = new EthereumTransactionProcessor(
            BlobBaseFeeCalculator.Instance, _specProvider, state, virtualMachine, codeInfoRepository, LimboLogs.Instance);

        bool approvalFailure = rollback == RipemdRollback.ApprovalFailure;
        if (!approvalFailure)
        {
            state.CreateAccount(Sender, 1.Ether);
            state.InsertCode(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), Spec);
        }

        // An ASSERT assertion observes the finished body, so the frame that touches RIPEMD-160 has to
        // succeed for its touch to reach the rollback; every other shape rolls the touching frame back.
        byte[] touchCode = rollback is RipemdRollback.AssertFrameFailure
            ? Prepare.EvmCode.Call(ripemd, 50_000).Op(Instruction.STOP).Done
            : approvalFailure
                ? Bytes.Concat(Prepare.EvmCode.Call(ripemd, 50_000).Done, ApproveCode(FrameFlags.ApprovePayment))
                : Prepare.EvmCode.Call(ripemd, 50_000).Revert(0, 0).Done;
        state.CreateAccount(Observer, approvalFailure ? 1.Ether : UInt256.Zero);
        state.InsertCode(Observer, touchCode, Spec);
        if (rollback is RipemdRollback.AssertFrameFailure)
        {
            state.CreateAccount(Recipient, UInt256.Zero);
            state.InsertCode(Recipient, Prepare.EvmCode.Revert(0, 0).Done, Spec);
        }
        else if (approvalFailure)
        {
            // Sets the payer the failed approval never did, so the transaction still commits.
            state.CreateAccount(Recipient, 1.Ether);
            state.InsertCode(Recipient, ApproveCode(FrameFlags.ApprovePayment), Spec);
        }

        if (createRipemd)
        {
            state.CreateAccount(ripemd, UInt256.Zero);
        }

        // Committed under a pre-EIP-158 spec so the empty account reaches the trie rather than being
        // cleared by the very rule under test.
        state.Commit(Frontier.Instance);

        Transaction tx = BuildRipemdTx(rollback);
        Block block = Build.A.Block.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        FrameReceiptTracer tracer = new();
        TransactionResult result = processor.Execute(tx, new BlockExecutionContext(block.Header, Spec), tracer);

        // Neither direction the root comparison can see on its own: a transaction that stopped
        // committing, and a rollback that stopped happening, both leave the two arms matching.
        Assert.That(result.TransactionExecuted, Is.True, "the scenario must commit, or the two arms match trivially");
        if (rollback is RipemdRollback.AssertFrameFailure)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.FrameReceipts![1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess),
                    "the touching frame must succeed, or its touch never reaches the ASSERT rollback");
                Assert.That(tracer.FrameReceipts[2].Status, Is.EqualTo(TxFrameReceipt.StatusFailure),
                    "the ASSERT assertion must fail, or nothing is rolled back");
            }
        }
        else
        {
            // The approval-failure layout leads with the sender's proof frame.
            int touchingFrame = rollback is RipemdRollback.ApprovalFailure ? 2 : 1;
            Assert.That(tracer.FrameReceipts![touchingFrame].Status, Is.EqualTo(TxFrameReceipt.StatusFailure),
                "the touching frame must be rolled back, or the touch is never at risk");
        }

        // The processor commits without roots, as it does per transaction in block processing; the
        // block-level commit is what flushes the EIP-158 deletions into the trie.
        state.Commit(Spec);
        state.CommitTree(1);
        return state.StateRoot;
    }

    private static Transaction BuildRipemdTx(RipemdRollback rollback)
    {
        switch (rollback)
        {
            case RipemdRollback.BatchUnroll:
                // The flag binds a frame to its successor, so the touching frame needs one to unroll onto.
                return FrameTx(nonce: 0, SelfVerifyFrame(),
                    Frame(FrameMode.Default, FrameFlags.AtomicBatch, target: Observer),
                    Frame(FrameMode.Default, target: Recipient));
            case RipemdRollback.AssertFrameFailure:
                return FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer),
                    Frame(FrameMode.Assert, target: Recipient));
            case RipemdRollback.ApprovalFailure:
                {
                    // A codeless sender approves execution through the default code, leaving the payer unset so a
                    // payment-only APPROVE is admissible; a zero state-gas limit then starves its new-account charge.
                    return ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA, DefaultCodeVerifyFrame(FrameFlags.ApproveExecution),
                        new TxFrame(FrameMode.Default, FrameFlags.ApprovePayment, Observer, 200_000, 0, UInt256.Zero, default),
                        Frame(FrameMode.Default, FrameFlags.ApprovePayment, target: Recipient));
                }
            default:
                return FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));
        }
    }

    private static TxFrame SelfVerifyFrame() =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, default);

    /// <summary>A self-verify frame whose state budget funds the <c>NONCE_MANAGER</c> slots
    /// <paramref name="freshKeyCount"/> first-use keys create at payment approval.</summary>
    private static TxFrame KeyedSelfVerifyFrame(int freshKeyCount) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null,
            executionGasLimit: 200_000, (ulong)(freshKeyCount * GasCostOf.SSetState), UInt256.Zero, default);

    private static TxFrame Frame(FrameMode mode, FrameFlags flags = FrameFlags.None, Address? target = null, UInt256 value = default, byte[]? data = null, ulong stateGasLimit = DefaultFrameStateGasLimit) =>
        new(mode, flags, target, executionGasLimit: 200_000, stateGasLimit, value, data ?? Array.Empty<byte>());

    private static TxFrame[] RepeatedFrames(int count)
    {
        TxFrame[] frames = new TxFrame[count];
        Array.Fill(frames, Frame(FrameMode.Sender, target: Recipient));
        return frames;
    }

    private static Transaction FrameTx(ulong nonce, params TxFrame[] frames) =>
        new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = nonce,
            SenderAddress = Sender,
            Frames = frames,
            GasPrice = 1, // max_priority_fee_per_gas
            // Ample at a zero base fee, so the tip of 1 per gas bounds max_cost to max_gas.
            MaxFee = DefaultMaxFee,
        };

    private const ulong DefaultMaxFeeWei = 1_000_000_000_000_000_000;
    private static readonly UInt256 DefaultMaxFee = DefaultMaxFeeWei;

    [Test]
    public void Execute_AssertionOpcodeOutsideAssertFrame_HaltsExceptionally(
        [Values(Instruction.TXTRACE, Instruction.EVENTDATACOPY)] Instruction opcode)
    {
        // Four operands cover the widest of the three; a halt leaves any surplus unread.
        DeploySmartSender(Prepare.EvmCode
            .PushData(0).PushData(0).PushData(0).PushData(0).Op(opcode)
            .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done);

        Assert.That(Process(FrameTx(nonce: 0, SelfVerifyFrame())).TransactionExecuted, Is.False);
    }

    /// <summary>A transaction or a non-proof frame calling a protocol verifier halts, whatever code its account holds.</summary>
    [Test]
    public void Execute_MessageCallToAProtocolVerifier_Halts([Values] bool fromFrame, [Values] bool delegatesToStop)
    {
        Address verifier = Eip8141Constants.Secp256k1VerifierAddress;
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
        if (delegatesToStop) DeployContract(verifier, [.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]);
        if (fromFrame) DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = fromFrame
            ? FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: verifier))
            : OrdinaryCall(verifier);

        FrameReceiptTracer tracer = ProcessVerifierCall(tx, verifier);

        if (fromFrame) Assert.That(tracer.FrameReceipts?[1].Status, Is.EqualTo(TxFrameReceipt.StatusFailure));
        else Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Failure));
    }

    [Test]
    public void Execute_NestedCallToAProtocolVerifier_RecordsVerifierWithoutDelegate(
        [Values(Instruction.CALL, Instruction.CALLCODE, Instruction.DELEGATECALL, Instruction.STATICCALL)] Instruction call)
    {
        Address verifier = Eip8141Constants.Secp256k1VerifierAddress;
        DeployContract(verifier, [.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]);
        Prepare caller = call switch
        {
            Instruction.CALL => Prepare.EvmCode.Call(verifier, 10_000),
            Instruction.CALLCODE => Prepare.EvmCode.CallCode(verifier, 10_000),
            Instruction.DELEGATECALL => Prepare.EvmCode.DelegateCall(verifier, 10_000),
            Instruction.STATICCALL => Prepare.EvmCode.StaticCall(verifier, 10_000),
            _ => throw new ArgumentOutOfRangeException(nameof(call))
        };
        DeployContract(Observer, caller.STOP().Done);

        FrameReceiptTracer tracer = ProcessVerifierCall(OrdinaryCall(Observer), verifier);

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    private FrameReceiptTracer ProcessVerifierCall(Transaction tx, Address verifier)
    {
        (EthereumTransactionProcessor processor, TracedAccessWorldState state) = TracedProcessor();
        FrameReceiptTracer tracer = new();

        TransactionResult result = Process(processor, tx, tracer: tracer);

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        BlockAccessListAtIndex? bal = state.GetGeneratingBlockAccessList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bal?.GetAccountChanges(verifier), Is.Not.Null);
            Assert.That(bal?.GetAccountChanges(Recipient), Is.Null, "a verifier's stored delegation is ignored");
        }
        return tracer;
    }

    [Test]
    public void Execute_DelegationToProtocolVerifier_RunsEmptyCodeOnlyAfterActivation([Values] bool enabled, [Values] bool useOverride)
    {
        _spec.IsEip8141Enabled = enabled;
        Address verifier = Eip8141Constants.Secp256k1VerifierAddress;
        DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. verifier.Bytes]);
        Transaction tx = OrdinaryCall(Observer);
        byte[] code = Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done;
        OverridableCodeInfoRepository repository = new(new EthereumCodeInfoRepository(_stateProvider), _stateProvider);
        if (useOverride)
        {
            _stateProvider.ApplyStateOverridesNoCommit(repository, new Dictionary<Address, AccountOverride> { [verifier] = new() { Code = code } }, Spec);
        }
        else
        {
            DeployContract(verifier, code);
        }

        CallOutputTracer tracer = new();
        TransactionResult result = Process(BuildProcessor(_stateProvider, repository), tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.StatusCode, Is.EqualTo(enabled ? StatusCode.Success : StatusCode.Failure));
        }
    }

    private Transaction OrdinaryCall(Address target)
    {
        DeployContract(TestItem.AddressD, [], 1.Ether);
        return Build.A.Transaction
            .WithType(TxType.EIP1559)
            .WithTo(target)
            .WithGasLimit(100_000)
            .WithMaxFeePerGas(1)
            .WithMaxPriorityFeePerGas(1)
            .WithChainId(TestBlockchainIds.ChainId)
            .SignedAndResolved(TestItem.PrivateKeyD).TestObject;
    }

    // The opcodes are in the jump table for every transaction once EIP-7906 is on.
    [Test]
    public void Execute_AssertionOpcodeInOrdinaryTransaction_HaltsExceptionally(
        [Values(Instruction.TXTRACE, Instruction.EVENTDATACOPY)] Instruction opcode)
    {
        DeployContract(Recipient, Prepare.EvmCode
            .PushData(0).PushData(0).PushData(0).PushData(0).Op(opcode).Op(Instruction.STOP).Done);
        Transaction tx = OrdinaryCall(Recipient);
        CallOutputTracer tracer = new();
        TransactionResult result = Process(tx, tracer: tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Failure));
        }
    }

    // Negative control: proves a passing assertion above is not just an inert harness.
    [Test]
    public void Execute_TxTrace_WrongExpectation_FailsTheAssertion()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(99).PushData(5).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, AssertAll((Txtrace(0x09, 0), To32(100))));

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient)));

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Failure));
    }

    [TestCase(false, TestName = "Execute_TxTrace_EnumeratesStorageChangesAndCounts_Sequential")]
    [TestCase(true, TestName = "Execute_TxTrace_EnumeratesStorageChangesAndCounts_Parallel")]
    public void Execute_TxTrace_EnumeratesStorageChangesAndCounts(bool parallel)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(99).PushData(5).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, AssertAll(
            (Txtrace(0x01, 0), To32(1)),
            (Txtrace(0x02, 0), To32(0)),
            (Txtrace(0x07, 0), To32(AddressAsWord(Observer))),
            (Txtrace(0x08, 0), To32(0)),
            (Txtrace(0x09, 0), To32(99)),
            (Txtrace(0x0A, 0), To32(5))));

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient)), parallel);

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    [Test]
    public void Execute_TxTraceAndEventDataCopy_ReadTransactionLogs()
    {
        UInt256 data = 123456789;
        UInt256 topic = 777;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .PushData(data).PushData(0).Op(Instruction.MSTORE)
            .PushData(topic).PushData(32).PushData(0).Op(Instruction.LOG1)
            .Op(Instruction.STOP).Done);
        DeployContract(Recipient, AssertAll(
            (Txtrace(0x11, 0), To32(1)),
            (Txtrace(0x12, 0), To32(AddressAsWord(Observer))),
            (Txtrace(0x13, 0), To32(1)),
            (Txtrace(0x14, 0), To32(topic)),
            (Txtrace(0x18, 0), To32(32)),
            (Prepare.EvmCode.PushData(32).PushData(0).PushData(0).PushData(0)
                .Op(Instruction.EVENTDATACOPY).PushData(0).Op(Instruction.MLOAD).Done, To32(data))));

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient)));

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    // Emits one LOG1 carrying a 32-byte data word, so the event params below have something to read.
    private void DeploySingleLogEmitter()
        => DeployContract(Observer, Prepare.EvmCode
            .PushData((UInt256)123456789).PushData(0).Op(Instruction.MSTORE)
            .PushData((UInt256)777).PushData(32).PushData(0).Op(Instruction.LOG1)
            .Op(Instruction.STOP).Done);

    private (TransactionResult result, CallOutputTracer tracer) ProcessSingleLogAssertFrame()
        => ProcessTraced(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient)));

    // Out-of-range halts rather than zero-padding, and the bound is checked even for a zero-length
    // read — the case where implementations diverge, and what reference tests will be diffed against.
    [TestCase(0u, 32u, ExpectedResult = StatusCode.Success, TestName = "Execute_EventDataCopy_WholeRange_Copies")]
    [TestCase(32u, 0u, ExpectedResult = StatusCode.Success, TestName = "Execute_EventDataCopy_ZeroLengthAtTheEnd_Copies")]
    [TestCase(1u, 32u, ExpectedResult = StatusCode.Failure, TestName = "Execute_EventDataCopy_RangeOverrunsTheEnd_HaltsExceptionally")]
    [TestCase(0u, 33u, ExpectedResult = StatusCode.Failure, TestName = "Execute_EventDataCopy_LengthPastTheEnd_HaltsExceptionally")]
    [TestCase(33u, 0u, ExpectedResult = StatusCode.Failure, TestName = "Execute_EventDataCopy_ZeroLengthPastTheEnd_HaltsExceptionally")]
    public byte Execute_EventDataCopy_BoundsAreCheckedAgainstTheEventData(uint dataOffset, uint length)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeploySingleLogEmitter();
        DeployContract(Recipient, Prepare.EvmCode
            .PushData((UInt256)length).PushData((UInt256)dataOffset).PushData(0).PushData(0)
            .Op(Instruction.EVENTDATACOPY).Op(Instruction.STOP).Done);

        (_, CallOutputTracer tracer) = ProcessSingleLogAssertFrame();

        return tracer.StatusCode;
    }

    [TestCase((byte)0x14, ExpectedResult = StatusCode.Success, TestName = "Execute_TxTraceTopic_PresentTopic_Reads")]
    [TestCase((byte)0x15, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceTopic_MissingTopic1_HaltsExceptionally")]
    [TestCase((byte)0x16, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceTopic_MissingTopic2_HaltsExceptionally")]
    [TestCase((byte)0x17, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceTopic_MissingTopic3_HaltsExceptionally")]
    public byte Execute_TxTraceEventTopic_MissingTopicHalts(byte param)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeploySingleLogEmitter();
        DeployContract(Recipient, [.. Txtrace(param, 0), (byte)Instruction.STOP]);

        (_, CallOutputTracer tracer) = ProcessSingleLogAssertFrame();

        return tracer.StatusCode;
    }

    // A count param marks in2 "must be 0"; a halt inside an ASSERT frame surfaces as a failed transaction.
    [TestCase(0, ExpectedResult = StatusCode.Success, TestName = "Execute_TxTraceCountParam_ZeroIndex_Succeeds")]
    [TestCase(1, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceCountParam_NonZeroIndex_HaltsExceptionally")]
    public byte Execute_TxTraceCountParam_IndexMustBeZero(int index)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.PushData((UInt256)index).PushData(0).Op(Instruction.TXTRACE).Op(Instruction.STOP).Done);

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient)));

        return tracer.StatusCode;
    }

    // The eth_call case deposits the code through the repository into the recorder the processor started itself.
    [TestCase(false, false, TestName = "Execute_TxTrace_Create2_ListsTheCodeAndNonceChanges")]
    [TestCase(true, false, TestName = "Execute_TxTrace_Create2_ListsTheCodeAndNonceChanges_Parallel")]
    [TestCase(false, true, TestName = "CallAndRestore_TxTrace_Create2_ListsTheCodeAndNonceChanges")]
    public void Execute_TxTrace_Create2_ListsTheCodeAndNonceChanges(bool parallel, bool simulatesCall)
    {
        byte[] runtimeCode = Prepare.EvmCode.Op(Instruction.STOP).Done;
        byte[] initCode = Prepare.EvmCode.ForInitOf(runtimeCode).Done;
        byte[] salt = new byte[32];
        Address deployed = ContractAddress.From(Observer, salt, initCode);

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Create2(initCode, salt, UInt256.Zero).Op(Instruction.POP).Op(Instruction.STOP).Done);
        Address[] nonces = SortedAscending(Sender, Observer, deployed);
        List<(byte[] producer, byte[] expected32)> asserts =
        [
            (Txtrace(0x02, 0), To32(1)),
            (Txtrace(0x0B, 0), To32(AddressAsWord(deployed))),
            (Txtrace(0x0C, 0), Keccak.OfAnEmptyString.BytesToArray()),
            (Txtrace(0x0D, 0), Keccak.Compute(runtimeCode).BytesToArray()),
            (Txtrace(0x03, 0), To32((UInt256)nonces.Length)),
        ];
        for (int i = 0; i < nonces.Length; i++)
        {
            asserts.Add((Txtrace(0x0E, (UInt256)i), To32(AddressAsWord(nonces[i]))));
            asserts.Add((Txtrace(0x0F, (UInt256)i), To32(0)));
            asserts.Add((Txtrace(0x10, (UInt256)i), To32(1)));
        }
        DeployContract(Recipient, AssertAll([.. asserts]));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient));

        (_, CallOutputTracer tracer) = simulatesCall ? CallSimulated(tx) : ProcessTraced(tx, parallel);

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    // The transient code is installed through the repository, so the eth_call case proves the write reaches
    // the recorder the processor started itself.
    [TestCase(false, TestName = "Execute_TxTrace_Tcreate_ListsTheCodeChange")]
    [TestCase(true, TestName = "CallAndRestore_TxTrace_Tcreate_ListsTheCodeChange")]
    public void Execute_TxTrace_Tcreate_ListsTheCodeChange(bool simulatesCall)
    {
        UseBogotaWithEip8360();
        byte[] runtimeCode = Prepare.EvmCode.Op(Instruction.STOP).Done;
        byte[] initCode = Prepare.EvmCode.ForInitOf(runtimeCode).Done;
        byte[] salt = new byte[32];
        Address tcreated = ContractAddress.FromTransientCreate(Observer, salt, initCode);

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.TCreate(initCode, salt, 0).Op(Instruction.POP).Op(Instruction.STOP).Done);
        DeployContract(Recipient, AssertAll(
            (Txtrace(0x02, 0), To32(1)),
            (Txtrace(0x0B, 0), To32(AddressAsWord(tcreated))),
            (Txtrace(0x0C, 0), Keccak.OfAnEmptyString.BytesToArray()),
            (Txtrace(0x0D, 0), Keccak.Compute(runtimeCode).BytesToArray())));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient));

        (_, CallOutputTracer tracer) = simulatesCall ? CallSimulated(tx) : ProcessTraced(tx);

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    [TestCase((byte)0x03, 0u, ExpectedResult = StatusCode.Success, TestName = "Execute_TxTraceNoncesChanged_ZeroIndex_Reads")]
    [TestCase((byte)0x03, 1u, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceNoncesChanged_NonZeroIndex_HaltsExceptionally")]
    [TestCase((byte)0x02, 1u, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceCodesChanged_NonZeroIndex_HaltsExceptionally")]
    [TestCase((byte)0x10, 0u, ExpectedResult = StatusCode.Success, TestName = "Execute_TxTraceNonceAfter_SenderEntry_Reads")]
    [TestCase((byte)0x0E, 1u, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceNonceAddress_PastTheEnd_HaltsExceptionally")]
    [TestCase((byte)0x0F, 1u, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceNonceBefore_PastTheEnd_HaltsExceptionally")]
    [TestCase((byte)0x0B, 0u, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceCodeAddress_EmptyTable_HaltsExceptionally")]
    [TestCase((byte)0x0D, 0u, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceCodeAfter_EmptyTable_HaltsExceptionally")]
    [TestCase((byte)0x1A, 0u, ExpectedResult = StatusCode.Success, TestName = "Execute_TxTraceGasPayer_Reads")]
    [TestCase((byte)0x1B, 0u, ExpectedResult = StatusCode.Failure, TestName = "Execute_TxTraceParamPastGasPayer_HaltsExceptionally")]
    public byte Execute_TxTraceCodeAndNonceTables_HaltOutOfRange(byte param, uint index)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, AssertAll(
            (Txtrace(0x02, 0), To32(0)),
            (Txtrace(0x03, 0), To32(1)),
            (Txtrace(0x0E, 0), To32(AddressAsWord(Sender))),
            (Txtrace(0x0F, 0), To32(0)),
            (Txtrace(0x10, 0), To32(1)),
            ([.. Txtrace(param, index), (byte)Instruction.POP, (byte)Instruction.PUSH1, 1], To32(1))));

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient)));

        return tracer.StatusCode;
    }

    public enum StorageWipe { WipeOnly, WriteOtherKey, WriteSameKeyThenRevert, RewritePrestate }

    [TestCase(StorageWipe.WipeOnly, 0ul, 0, false, TestName = "Execute_TxTrace_StorageWipe_UnwrittenSlotsAreNotListed")]
    [TestCase(StorageWipe.WriteOtherKey, 7ul, 1, false, TestName = "Execute_TxTrace_StorageWipe_WrittenSlotReadsItsPrestate")]
    [TestCase(StorageWipe.WriteSameKeyThenRevert, 5ul, 0, false, TestName = "Execute_TxTrace_StorageWipe_RevertedCreationKeepsThePrestate")]
    [TestCase(StorageWipe.RewritePrestate, 5ul, 0, false, TestName = "Execute_TxTrace_StorageWipe_RewrittenPrestateIsNotAChange")]
    [TestCase(StorageWipe.WipeOnly, 0ul, 0, true, TestName = "Execute_TxTrace_StorageWipe_UnwrittenSlotsAreNotListed_Parallel")]
    [TestCase(StorageWipe.WriteOtherKey, 7ul, 1, true, TestName = "Execute_TxTrace_StorageWipe_WrittenSlotReadsItsPrestate_Parallel")]
    [TestCase(StorageWipe.WriteSameKeyThenRevert, 5ul, 0, true, TestName = "Execute_TxTrace_StorageWipe_RevertedCreationKeepsThePrestate_Parallel")]
    [TestCase(StorageWipe.RewritePrestate, 5ul, 0, true, TestName = "Execute_TxTrace_StorageWipe_RewrittenPrestateIsNotAChange_Parallel")]
    public void Execute_TxTrace_StorageWipe_ReadsTheTruePrestate(StorageWipe wipe, ulong afterA, int slotsChanged, bool parallel)
    {
        UInt256 keyA = 0xa1;
        UInt256 keyB = 0xb2;
        byte[] initCode = wipe switch
        {
            StorageWipe.WipeOnly => Prepare.EvmCode.Op(Instruction.STOP).Done,
            StorageWipe.WriteOtherKey => Prepare.EvmCode.PushData(7).PushData(keyA).Op(Instruction.SSTORE).Op(Instruction.STOP).Done,
            StorageWipe.WriteSameKeyThenRevert => Prepare.EvmCode.PushData(7).PushData(keyA).Op(Instruction.SSTORE).PushData(0).PushData(0).Op(Instruction.REVERT).Done,
            _ => Prepare.EvmCode.PushData(5).PushData(keyA).Op(Instruction.SSTORE).Op(Instruction.STOP).Done,
        };
        byte[] salt = new byte[32];
        Address created = ContractAddress.From(Observer, salt, initCode);

        _stateProvider.CreateAccount(created, 1);
        _stateProvider.Set(new StorageCell(created, keyA), 5);
        _stateProvider.Set(new StorageCell(created, keyB), 9);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Create2(initCode, salt, UInt256.Zero).Op(Instruction.POP).Op(Instruction.STOP).Done);
        List<(byte[] producer, byte[] expected32)> asserts =
        [
            (Txtrace(0x01, 0), To32((UInt256)slotsChanged)),
            (Txtrace(0x02, 0), To32(0)),
        ];
        if (slotsChanged == 1)
        {
            asserts.Add((Txtrace(0x07, 0), To32(AddressAsWord(created))));
            asserts.Add((Txtrace(0x08, 0), To32(5)));
            asserts.Add((Txtrace(0x09, 0), To32(afterA)));
            asserts.Add((Txtrace(0x0A, 0), To32(keyA)));
        }
        DeployContract(Recipient, AssertAll([.. asserts]));

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient)), parallel);

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    // Payer and max cost come from the frame context rather than the diff, so max cost is read back
    // against what approval collected from the payer, which nothing else has moved yet.
    [Test]
    public void Execute_TxTrace_ReadsThePayerAndMaxCost()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, AssertAll(
            (Txtrace(0x1A, 0), To32(AddressAsWord(Sender))),
            ([.. Txtrace(0x19, 0), .. Prepare.EvmCode.PushData(Sender).Op(Instruction.BALANCE).PushData(1.Ether).Op(Instruction.SUB).Done, (byte)Instruction.EQ], To32(1))));

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient)));

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    public enum BalanceMove { Net, NetZero, Reverted }

    private static TestCaseData[] BalancePrestateScenarios() =>
    [
        new TestCaseData(BalanceMove.Net) { TestName = "Execute_TxTraceBalance_NetChange_SeparatesBeforeFromAfter" },
        new TestCaseData(BalanceMove.NetZero) { TestName = "Execute_TxTraceBalance_NetZeroMove_IsNotListed" },
        new TestCaseData(BalanceMove.Reverted) { TestName = "Execute_TxTraceBalance_RevertedMove_KeepsThePreTxCapture" },
    ];

    [TestCaseSource(nameof(BalancePrestateScenarios))]
    public void Execute_TxTraceBalance_ReadsThePreTxCapture(BalanceMove move)
    {
        UInt256 initial = 5_000;
        UInt256 transferred = 1_000;
        Address sink = TestItem.AddressD;

        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        if (move == BalanceMove.Reverted)
        {
            DeployContract(sink, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        }

        DeployContract(Observer, move == BalanceMove.Net
            ? Prepare.EvmCode.Op(Instruction.STOP).Done
            : Prepare.EvmCode.CallWithValue(sink, 50_000, transferred).Op(Instruction.POP).Op(Instruction.STOP).Done,
            initial);
        Address[] changed = SortedAscending(Sender, move == BalanceMove.NetZero ? sink : Observer);
        List<(byte[] producer, byte[] expected32)> asserts = [(Txtrace(0x00, 0), To32((UInt256)changed.Length))];
        for (int i = 0; i < changed.Length; i++)
        {
            asserts.Add((Txtrace(0x04, (UInt256)i), To32(AddressAsWord(changed[i]))));
            if (changed[i] != Observer) continue;
            asserts.Add((Txtrace(0x05, (UInt256)i), To32(initial)));
            asserts.Add((Txtrace(0x06, (UInt256)i), To32(initial + transferred)));
        }
        DeployContract(Recipient, AssertAll([.. asserts]));

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer, value: transferred),
            Frame(FrameMode.Assert, target: Recipient)));

        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
    }

    [Test]
    public void SetGeneratingBlockAccessList_SourceWithoutTheOverride_ThrowsRatherThanSilentlyDisablingDiffs()
    {
        IBlockAccessListSource readOnly = new SinglePropertyBlockAccessListSource();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => readOnly.SetGeneratingBlockAccessList(new BlockAccessListAtIndex()),
                Throws.TypeOf<NotSupportedException>());
            Assert.That(readOnly.GeneratedBlockAccessList, Is.Null);
        }
    }

    private sealed class SinglePropertyBlockAccessListSource : IBlockAccessListSource
    {
        public BlockAccessListAtIndex? GeneratedBlockAccessList => null;
    }

    // TXTRACE stack order is (param, index) with param on top.
    private static byte[] Txtrace(byte param, UInt256 index)
        => Prepare.EvmCode.PushData(index).PushData((UInt256)param).Op(Instruction.TXTRACE).Done;

    private static Address[] SortedAscending(params Address[] addresses)
    {
        Array.Sort(addresses, static (x, y) => x.Bytes.SequenceCompareTo(y.Bytes));
        return addresses;
    }

    private static byte[] To32(in UInt256 value)
    {
        byte[] bytes = new byte[32];
        value.ToBigEndian(bytes);
        return bytes;
    }

    /// <summary>Builds ASSERT bytecode that reverts unless every <paramref name="asserts"/> snippet
    /// produces its expected word. A failed assertion shows up as the frame receipt status.</summary>
    private static byte[] AssertAll(params (byte[] producer, byte[] expected32)[] asserts)
    {
        int total = 0;
        foreach ((byte[] producer, _) in asserts) total += producer.Length + 39;
        int failDest = total + 1; // JUMPDEST sits right after the trailing STOP

        System.Collections.Generic.List<byte> code = [];
        foreach ((byte[] producer, byte[] expected32) in asserts)
        {
            code.AddRange(producer);
            code.Add((byte)Instruction.PUSH32);
            code.AddRange(expected32);
            code.Add((byte)Instruction.EQ);
            code.Add((byte)Instruction.ISZERO);
            code.Add((byte)Instruction.PUSH2);
            code.Add((byte)(failDest >> 8));
            code.Add((byte)(failDest & 0xff));
            code.Add((byte)Instruction.JUMPI);
        }
        code.Add((byte)Instruction.STOP);
        code.Add((byte)Instruction.JUMPDEST);
        code.Add((byte)Instruction.PUSH0);
        code.Add((byte)Instruction.PUSH0);
        code.Add((byte)Instruction.REVERT);
        return code.ToArray();
    }

    private (TransactionResult result, CallOutputTracer tracer) ProcessTraced(Transaction tx, bool parallel = false)
        => ProcessTraced(tx, out _, parallel);

    private (TransactionResult result, CallOutputTracer tracer) ProcessTraced(Transaction tx, out BlockAccessListAtIndex slice, bool parallel = false)
    {
        CallOutputTracer tracer = new();
        return (ProcessTraced(tx, tracer, out slice, parallel), tracer);
    }

    private TransactionResult ProcessTraced(Transaction tx, ITxTracer tracer, bool parallel = false)
        => ProcessTraced(tx, tracer, out _, parallel);

    private TransactionResult ProcessTraced(Transaction tx, ITxTracer tracer, out BlockAccessListAtIndex slice, bool parallel)
    {
        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor(parallel);
        slice = tracedState.GetGeneratingBlockAccessList()!;

        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        return tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), tracer);
    }

    /// <summary>Runs <paramref name="tx"/> as <c>eth_call</c> does: a plain world state and no block-level
    /// slice, so the processor must start its own recorder to read the diff.</summary>
    private (TransactionResult result, CallOutputTracer tracer) CallSimulated(Transaction tx)
        => CallSimulated(tx, _stateProvider, out _);

    /// <summary>Runs <paramref name="tx"/> over a recorder holding no slice, as a block processing env between slices.</summary>
    private (TransactionResult result, CallOutputTracer tracer) CallSimulated(Transaction tx, out TracedAccessWorldState idleRecorder)
    {
        idleRecorder = new(_stateProvider, parallel: false);
        return CallSimulated(tx, idleRecorder, out _);
    }

    private (TransactionResult result, CallOutputTracer tracer) CallSimulated(Transaction tx, IWorldState state, out EthereumVirtualMachine virtualMachine)
        => CallSimulated(tx, SimulatingProcessor(state, out virtualMachine));

    private static (TransactionResult result, CallOutputTracer tracer) CallSimulated(Transaction tx, ITransactionProcessor processor)
    {
        CallOutputTracer tracer = new();
        return (processor.CallAndRestore(tx, tracer), tracer);
    }

    private WorldStateExposingProcessor SimulatingProcessor(IWorldState state, out EthereumVirtualMachine virtualMachine)
    {
        EthereumCodeInfoRepository codeInfoRepository = new(state);
        virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        WorldStateExposingProcessor processor = new(_specProvider, state, virtualMachine, codeInfoRepository);

        BlockHeader header = Build.A.BlockHeader.WithNumber(1)
            .WithBeneficiary(Beneficiary)
            .WithGasLimit(30_000_000).TestObject;
        processor.SetBlockExecutionContext(new BlockExecutionContext(header, Spec));
        return processor;
    }

    private sealed class WorldStateExposingProcessor(ISpecProvider specProvider, IWorldState worldState, IVirtualMachine virtualMachine, ICodeInfoRepository codeInfoRepository)
        : EthereumTransactionProcessorBase(BlobBaseFeeCalculator.Instance, specProvider, worldState, virtualMachine, codeInfoRepository, LimboLogs.Instance)
    {
        public new IWorldState WorldState => base.WorldState;
    }

    // RPC processors are pooled, so the recorder must come off again after the call and serve the next ASSERT frame.
    [Test]
    public void CallAndRestore_Assertion_RestoresThePlainWorldStateAndReusesTheRecorder()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, AssertAll((Txtrace(0x01, 0), To32(0))));
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient));
        WorldStateExposingProcessor processor = SimulatingProcessor(_stateProvider, out _);

        (_, CallOutputTracer first) = CallSimulated(tx, processor);
        IWorldState afterFirst = processor.WorldState;
        (_, CallOutputTracer second) = CallSimulated(tx, processor);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(afterFirst, Is.SameAs(_stateProvider));
            Assert.That(second.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(processor.WorldState, Is.SameAs(_stateProvider));
        }
    }

    [Test]
    public void CallAndRestore_Assertion_ReadsTheTransactionDiffWithoutABlockAccessList()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(99).PushData(5).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, AssertAll(
            (Txtrace(0x01, 0), To32(1)),            // slots_changed
            (Txtrace(0x09, 0), To32(99)),           // slot value after
            (Txtrace(0x08, 0), To32(0))));

        (TransactionResult result, CallOutputTracer tracer) = CallSimulated(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription ?? result.Error.ToString());
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
        }
    }

    // The shared diff view is built once per transaction, which only holds while the ASSERT frames
    // trail and move no value. eth_call reaches the processor with no validator, so it re-checks both.
    private static TestCaseData[] UnvalidatedAssertFrameShapes() =>
    [
        new TestCaseData((object)new[]
        {
            SelfVerifyFrame(),
            Frame(FrameMode.Assert, target: Recipient),
            Frame(FrameMode.Default, target: Observer),
            Frame(FrameMode.Assert, target: Recipient),
        })
        { ExpectedResult = FrameTxValidation.AssertFrameNotTrailing, TestName = "CallAndRestore_AssertFrameFollowedByABodyFrame_IsMalformed" },
        new TestCaseData((object)new[]
        {
            SelfVerifyFrame(),
            Frame(FrameMode.Assert, target: Recipient, value: 1),
        })
        { ExpectedResult = FrameTxValidation.ValueOutsideSenderMode, TestName = "CallAndRestore_AssertFrameCarryingValue_IsMalformed" },
    ];

    [TestCaseSource(nameof(UnvalidatedAssertFrameShapes))]
    public string? CallAndRestore_StructurallyInvalidAssertFrames_AreRejected(TxFrame[] frames)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(99).PushData(5).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, AssertAll((Txtrace(0x01, 0), To32(1))));

        (TransactionResult result, _) = CallSimulated(FrameTx(nonce: 0, frames));

        Assert.That(result.TransactionExecuted, Is.False);
        return result.ErrorDescription;
    }

    // Displacing the block's own slice would silently drop the transaction from the block access list.
    [Test]
    public void Execute_AssertionWhileABlockAccessListIsRecording_KeepsTheBlockSlice()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(99).PushData(5).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        DeployContract(Recipient, AssertAll((Txtrace(0x01, 0), To32(1))));

        (_, CallOutputTracer tracer) = ProcessTraced(FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient)),
            out BlockAccessListAtIndex slice);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(slice.GetAccountChanges(Observer)?.StorageChangeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void CallAndRestore_Assertion_LeavesTheRecorderIdleAfterwards()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, AssertAll((Txtrace(0x01, 0), To32(0))));

        (_, CallOutputTracer tracer) = CallSimulated(
            FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient)), out TracedAccessWorldState idleRecorder);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(((IBlockAccessListSource)idleRecorder).GeneratedBlockAccessList, Is.Null);
        }
    }

    // The VM holds its last TxExecutionContext, and RPC processors are pooled, so a retained view
    // would keep a caller-sized diff and log payload alive while the pooled processor sits idle.
    [Test]
    public void CallAndRestore_Assertion_ReleasesTheDiffView()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, AssertAll((Txtrace(0x01, 0), To32(0))));

        (_, CallOutputTracer tracer) = CallSimulated(
            FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient)), _stateProvider, out EthereumVirtualMachine vm);

        Assert.That(vm.TxExecutionContext.FrameTxContext, Is.Not.Null,
            "the view is only released, so the context still proves the assertion ran");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(vm.TxExecutionContext.FrameTxContext!.AssertFrameDiffView, Is.Null);
        }
    }

    private const ulong HeadSlot = 1_001;
    private const ulong ReferencedSlot = 1_000;
    private const ulong RecentRootFrameGas = 100_000;

    private static TxFrame RecentRootVerifyFrame(params (ValueHash256 SourceId, ulong Slot, ValueHash256 Root)[] tuples) =>
        FrameTxTestFrames.RecentRootVerify(RecentRootFrameGas, tuples);

    [Test]
    public void Execute_Eip8272DeploymentTransaction_CreatesRecentRootCodeAtItsAddress()
    {
        Address deployer = new("0x14bf16d4c9842bf1EbF396e553477C66EB0a8A82");
        Transaction tx = new()
        {
            Type = TxType.Legacy,
            Nonce = 0,
            To = null,
            GasLimit = 0x13d620,
            GasPrice = 0xe8d4a51000,
            Data = Bytes.Concat(Bytes.FromHexString("0x61014080600a5f395ff3"), Eip8272Constants.RecentRootCode.Span),
            Signature = new Signature(new UInt256(0x539), new UInt256(0xfadf66b1e192785c), 27),
        };
        tx.Hash = tx.CalculateHash();
        tx.SenderAddress = new EthereumEcdsa(_specProvider.ChainId).RecoverAddress(tx);
        _stateProvider.CreateAccount(deployer, 2.Ether);
        _stateProvider.Commit(Spec);

        TransactionResult result = Process(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx.Hash, Is.EqualTo(new Hash256("0x56c2adbbfa3ba5dfe47adf48828f6c581134e39e14c3b80e06214de5e5875272")));
            Assert.That(tx.SenderAddress, Is.EqualTo(deployer));
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(_stateProvider.GetCodeHash(Eip8272Constants.RecentRootAddress), Is.EqualTo(Eip8272Constants.RecentRootCodeHash));
            Assert.That(_stateProvider.GetNonce(Eip8272Constants.RecentRootAddress), Is.EqualTo(1UL));
        }
    }

    private void DeployRecentRootContract()
    {
        if (_stateProvider.AccountExists(Eip8272Constants.RecentRootAddress))
        {
            return;
        }

        _stateProvider.CreateAccount(Eip8272Constants.RecentRootAddress, UInt256.Zero, 1);
        _stateProvider.InsertCode(Eip8272Constants.RecentRootAddress, Eip8272Constants.RecentRootCode, Spec);
        _stateProvider.Commit(Spec);
    }

    private (ValueHash256 SourceId, ulong Slot, ValueHash256 Root) CommitReference(ulong slot)
    {
        DeployRecentRootContract();
        ValueHash256 sourceId = RecentRootStore.SourceId(Observer, TestItem.KeccakA.ValueHash256);
        ValueHash256 root = TestItem.KeccakB.ValueHash256;
        _stateProvider.Set(RecentRootStore.ReferenceCell(sourceId, slot),
            RecentRootStore.EntryHash(sourceId, slot, root).ToUInt256());
        _stateProvider.Commit(Spec);
        return (sourceId, slot, root);
    }

    [TestCase(Instruction.APPROVE, (byte)0xAA, TestName = "RegistryByte_APPROVE_0xAA")]
    [TestCase(Instruction.TXPARAM, (byte)0xB0, TestName = "RegistryByte_TXPARAM_0xB0")]
    [TestCase(Instruction.FRAMEDATALOAD, (byte)0xB1, TestName = "RegistryByte_FRAMEDATALOAD_0xB1")]
    [TestCase(Instruction.FRAMEDATACOPY, (byte)0xB2, TestName = "RegistryByte_FRAMEDATACOPY_0xB2")]
    [TestCase(Instruction.FRAMEPARAM, (byte)0xB3, TestName = "RegistryByte_FRAMEPARAM_0xB3")]
    [TestCase(Instruction.HASCLAIM, (byte)0xB4, TestName = "RegistryByte_HASCLAIM_0xB4")]
    [TestCase(Instruction.TXTRACE, (byte)0xB6, TestName = "RegistryByte_TXTRACE_0xB6")]
    [TestCase(Instruction.EVENTDATACOPY, (byte)0xB7, TestName = "RegistryByte_EVENTDATACOPY_0xB7")]
    public void FrameOpcodeByte_MatchesTheSpecRegistry(Instruction opcode, byte registryByte)
        => Assert.That((byte)opcode, Is.EqualTo(registryByte));

    [TestCase((byte)0xB5, TestName = "UnallocatedFrameOpcode_0xB5_Halts")]
    [TestCase((byte)0xB8, TestName = "UnallocatedFrameOpcode_0xB8_Halts")]
    [TestCase((byte)0xB9, TestName = "UnallocatedFrameOpcode_0xB9_Halts")]
    [TestCase((byte)0xBA, TestName = "UnallocatedFrameOpcode_0xBA_Halts")]
    [TestCase((byte)0xBB, TestName = "UnallocatedFrameOpcode_0xBB_Halts")]
    [TestCase((byte)0xBC, TestName = "UnallocatedFrameOpcode_0xBC_Halts")]
    [TestCase((byte)0xBD, TestName = "UnallocatedFrameOpcode_0xBD_Halts")]
    [TestCase((byte)0xBE, TestName = "UnallocatedFrameOpcode_0xBE_Halts")]
    [TestCase((byte)0xBF, TestName = "UnallocatedFrameOpcode_0xBF_Halts")]
    public void Execute_UnallocatedFrameRangeOpcode_ExceptionallyHalts(byte opcode)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode
            .Op(opcode)
            .PushData(1).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Default, target: Observer));

        Assert.That(Process(tx, slotNumber: HeadSlot).TransactionExecuted, Is.True);
        AssertStorage(Observer, 0, UInt256.Zero);
    }

    [Test]
    public void Execute_KeyedNonceForkWithoutReferencesOrAssertions_RunsKeyedAndRefusesTheOtherEnvelopes()
    {
        _spec.IsEip8272Enabled = false;
        _spec.IsEip7906Enabled = false;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction keyed = FrameTx(nonce: 0, KeyedSelfVerifyFrame(freshKeyCount: 2));
        keyed.NonceKeys = [1, 7];
        Assert.That(Process(keyed).TransactionExecuted, Is.True);

        Transaction assertTx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient));
        TransactionResult assertResult = Process(assertTx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(assertResult.TransactionExecuted, Is.False);
            Assert.That(assertResult.ErrorDescription, Does.Contain(FrameTxValidation.AssertFrameNotEnabled));
        }
    }

    [Test]
    public void Execute_ReferenceForkWithoutKeyedNoncesOrAssertions_RunsReferenceAndRefusesTheOtherEnvelopes()
    {
        _spec.IsEip8250Enabled = false;
        _spec.IsEip7906Enabled = false;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction referencing = FrameTx(nonce: 0, RecentRootVerifyFrame(CommitReference(ReferencedSlot)), SelfVerifyFrame());
        Assert.That(Process(referencing, slotNumber: HeadSlot).TransactionExecuted, Is.True);

        Transaction keyed = FrameTx(nonce: 1, SelfVerifyFrame());
        keyed.NonceKeys = [7];
        TransactionResult keyedResult = Process(keyed);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(keyedResult.TransactionExecuted, Is.False);
            Assert.That(keyedResult.ErrorDescription, Does.Contain(FrameTxValidation.KeyedNoncesNotEnabled));
        }

        Transaction assertTx = FrameTx(nonce: 1, SelfVerifyFrame(), Frame(FrameMode.Assert, target: Recipient));
        TransactionResult assertResult = Process(assertTx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(assertResult.TransactionExecuted, Is.False);
            Assert.That(assertResult.ErrorDescription, Does.Contain(FrameTxValidation.AssertFrameNotEnabled));
        }
    }

    /// <summary>Every frame runs as its own top-level invocation, so a trace that kept only one root
    /// reported one frame's call tree and silently dropped the rest.</summary>
    [TestCase(false, TestName = "Execute_FrameTxTracedWithCallTracer_KeepsEveryExecutedFrame")]
    [TestCase(true, TestName = "Execute_FrameTxTracedWithCallTracerOnlyTopCall_KeepsEveryExecutedFrame")]
    public void Execute_FrameTxTracedWithCallTracer_KeepsEveryExecutedFrame(bool onlyTopCall)
    {
        Address verifyHelper = TestItem.AddressD;
        Address senderHelper = Recipient;

        // The VERIFY frame runs statically, so its nested call has to be a STATICCALL.
        DeploySmartSender(Bytes.Concat(
            Prepare.EvmCode.StaticCall(verifyHelper, 50_000).Op(Instruction.POP).Done,
            ApproveCode(FrameFlags.ApproveExecutionAndPayment)));
        DeployContract(verifyHelper, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, Prepare.EvmCode
            .Call(senderHelper, 50_000).Op(Instruction.POP)
            .PushData(42).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        DeployContract(senderHelper, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);

        (JsonDocument trace, TxFrameReceipt[] receipts) = TraceCall(tx, onlyTopCall);
        using JsonDocument document = trace;
        JsonElement root = document.RootElement;
        JsonElement frames = root.GetProperty("calls");

        AssertStorage(Observer, 0, 42, "the SENDER frame must have run");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("CALL"));
            Assert.That(root.GetProperty("from").GetString(), Is.EqualTo(Sender.ToString()));
            Assert.That(root.GetProperty("to").GetString(), Is.EqualTo(Eip8141Constants.EntryPointAddress.ToString()));
            Assert.That(root.TryGetProperty("value", out JsonElement rootValue) ? rootValue.GetString() : null, Is.EqualTo("0x0"),
                "the synthetic root must carry the same value field every other transaction's root does");
            Assert.That(HexValue(root, "gas"), Is.EqualTo(FrameGasBudget(tx)),
                "the transaction-wide limit belongs to the synthetic root, not to a frame");
            Assert.That(frames.GetArrayLength(), Is.EqualTo(2), "both executed frames belong in the trace");

            JsonElement verifyFrame = frames[0];
            Assert.That(verifyFrame.GetProperty("type").GetString(), Is.EqualTo("STATICCALL"));
            Assert.That(verifyFrame.GetProperty("to").GetString(), Is.EqualTo(Sender.ToString()));
            Assert.That(HexValue(verifyFrame, "gas"), Is.EqualTo(tx.Frames![0].ExecutionGasLimit),
                "a dispatched frame's gas is the limit it declared, as an undispatched one's is");
            Assert.That(HexValue(verifyFrame, "gasUsed"), Is.EqualTo(receipts[0].ExecutionGasUsed),
                "and its gasUsed is the execution gas its receipt records");

            JsonElement senderFrame = frames[1];
            Assert.That(senderFrame.GetProperty("type").GetString(), Is.EqualTo("CALL"));
            Assert.That(senderFrame.GetProperty("to").GetString(), Is.EqualTo(Observer.ToString()));
            Assert.That(HexValue(senderFrame, "gas"), Is.EqualTo(tx.Frames![1].ExecutionGasLimit));
            Assert.That(receipts[1].StateGasUsed, Is.GreaterThan(0UL), "the SENDER frame's new slot draws state gas");
            Assert.That(HexValue(senderFrame, "gasUsed"), Is.EqualTo(receipts[1].ExecutionGasUsed)
                .And.Not.EqualTo(HexValue(root, "gasUsed")),
                "each frame spends its own gas; the transaction's total belongs to the synthetic root");

            if (onlyTopCall)
            {
                Assert.That(verifyFrame.TryGetProperty("calls", out _), Is.False);
                Assert.That(senderFrame.TryGetProperty("calls", out _), Is.False);
            }
            else
            {
                Assert.That(verifyFrame.GetProperty("calls")[0].GetProperty("to").GetString(),
                    Is.EqualTo(verifyHelper.ToString()));
                Assert.That(senderFrame.GetProperty("calls")[0].GetProperty("to").GetString(),
                    Is.EqualTo(senderHelper.ToString()));
            }
        }
    }

    /// <summary>A <c>VERIFY</c> frame whose codeless target runs the EIP-8141 default code never enters the
    /// VM, so a trace built from what the VM reported would show the transaction's second frame as its only
    /// one.</summary>
    [Test]
    public void Execute_CodelessVerifyTargetTracedWithCallTracer_KeepsTheDefaultCodeFrame([Values] bool mux)
    {
        _stateProvider.CreateAccount(Sender, 1.Ether);
        DeployContract(Observer, Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        Transaction tx = ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA, DefaultCodeVerifyFrame(), Frame(FrameMode.Sender, target: Observer));

        using JsonDocument document = TraceCall(tx, mux: mux, throughReceipts: true).Trace;
        JsonElement frames = document.RootElement.GetProperty("calls");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames.GetArrayLength(), Is.EqualTo(3), "a default-code VERIFY frame is still a frame");
            Assert.That(frames[0].GetProperty("type").GetString(), Is.EqualTo("STATICCALL"));
            Assert.That(frames[0].GetProperty("to").GetString(), Is.EqualTo(Eip8141Constants.Secp256k1VerifierAddress.ToString()));
            Assert.That(frames[1].GetProperty("type").GetString(), Is.EqualTo("STATICCALL"));
            Assert.That(frames[1].GetProperty("to").GetString(), Is.EqualTo(Sender.ToString()));
            Assert.That(frames[1].TryGetProperty("error", out _), Is.False, "the default code approved");
            Assert.That(frames[2].GetProperty("to").GetString(), Is.EqualTo(Observer.ToString()));
        }
    }

    private static IEnumerable<TestCaseData> PreDispatchTraceCases()
    {
        foreach (PreDispatchExit exit in Enum.GetValues<PreDispatchExit>())
        {
            yield return new(exit, false, false);
            yield return new(exit, true, false);
            yield return new(exit, true, true);
        }
    }

    /// <summary>Each of the pre-dispatch exits of <c>ExecuteFrame</c> ends a frame without the VM ever
    /// reporting an action, and those are exactly the failed frames callTracer must render with an
    /// <c>error</c>.</summary>
    [TestCaseSource(nameof(PreDispatchTraceCases))]
    public void Execute_FrameFailingBeforeDispatch_IsTracedWithItsError(PreDispatchExit exit, bool throughReceipts, bool mux)
    {
        string expectedError = exit == PreDispatchExit.ValueTransfer ? "execution reverted" : "out of gas";
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        TxFrame failing = UndispatchedFrame(exit, out Address target);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), failing);

        using JsonDocument document = TraceCall(tx, mux: mux, throughReceipts: throughReceipts).Trace;
        JsonElement frames = document.RootElement.GetProperty("calls");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames.GetArrayLength(), Is.EqualTo(2), "a frame failing before dispatch is still a frame");
            Assert.That(frames[1].GetProperty("to").GetString(), Is.EqualTo(target.ToString()));
            Assert.That(frames[1].GetProperty("error").GetString(), Is.EqualTo(expectedError));
            Assert.That(document.RootElement.TryGetProperty("error", out JsonElement rootError), Is.EqualTo(throughReceipts),
                "the processor includes the transaction, while the receipts tracer reports aggregate frame failure");
            if (throughReceipts)
                Assert.That(rootError.GetString(), Is.EqualTo("frame failed"));
        }
    }

    /// <summary>An <c>ASSERT</c> frame failing before dispatch reverts the transaction without the VM
    /// reporting any error, so the root's <c>error</c> has to come from the processor's reason.</summary>
    [Test]
    public void Execute_AssertFrameFailingBeforeDispatch_TracesTheTransactionAsFailed()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        // Cold access costs more than the whole execution budget, so the frame halts before dispatch.
        TxFrame assertFrame = new(FrameMode.Assert, flags: FrameFlags.None, Recipient,
            executionGasLimit: Eip8038Constants.ColdAccountAccess - 1, stateGasLimit: 0, UInt256.Zero, default);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), assertFrame);

        using JsonDocument document = TraceCall(tx).Trace;
        JsonElement root = document.RootElement;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.TryGetProperty("error", out JsonElement rootError) ? rootError.GetString() : null,
                Is.EqualTo("ASSERT frame reverted"), "a reverted frame transaction must not serialise as a clean root");
            Assert.That(root.GetProperty("calls").GetArrayLength(), Is.EqualTo(2));
            Assert.That(root.GetProperty("calls")[1].GetProperty("error").GetString(), Is.EqualTo("out of gas"));
        }
    }

    /// <summary>An unrolled atomic batch keeps its frames' success status while dropping their logs, so a
    /// trace that renders logs by frame status shows events that never reached the receipt.</summary>
    [Test]
    public void Execute_AtomicBatchUnrollsAFrameThatLogged_TracesOnlyTheCommittedLogs([Values] bool mux)
    {
        Address afterBatch = TestItem.AddressD;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, LogEmitter(777));
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        DeployContract(afterBatch, LogEmitter(888));

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Observer),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Recipient),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Sender, target: afterBatch));

        (JsonDocument trace, TxFrameReceipt[] receipts) = TraceCall(tx, withLog: true, mux: mux, throughReceipts: true);
        using JsonDocument document = trace;
        JsonElement frames = document.RootElement.GetProperty("calls");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipts[1].Status, Is.EqualTo(TxFrameReceipt.StatusSuccess),
                "the unroll keeps the frame's status, so status alone cannot identify it");
            Assert.That(receipts[1].Logs, Is.Empty, "its log went back with its state");
            Assert.That(frames[1].TryGetProperty("logs", out _), Is.False,
                "an unrolled frame's logs must not survive in the trace either");
            Assert.That(receipts[3].Status, Is.EqualTo(TxFrameReceipt.StatusSkipped));
            Assert.That(frames[3].GetProperty("error").GetString(), Is.EqualTo("frame skipped"));
            Assert.That(HexValue(frames[3], "gasUsed"), Is.Zero);
            Assert.That(frames[4].GetProperty("logs").GetArrayLength(), Is.EqualTo(1),
                "the frame after the batch committed its log");
            Assert.That(HexValue(frames[4].GetProperty("logs")[0], "index"), Is.Zero,
                "the rollback renumbers the logs after it");
            Assert.That(CountLogs(document.RootElement), Is.EqualTo(TxFrameReceipt.ConcatLogs(receipts).Length),
                "the trace's logs are the receipt's logs");
        }
    }


    /// <summary>EIP-7906 keeps everything up to the validation prefix when an <c>ASSERT</c> frame reverts, so
    /// the prefix's logs stay in the receipt and a trace clearing the whole tree contradicts it.</summary>
    [Test]
    public void Execute_AssertFrameRevertsOverALoggingPrefix_TracesTheLogsTheReceiptKeeps([Values] bool mux)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, LogEmitter(999));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        // The deploy frame opening the prefix is the one prefix frame that is not static, so it can log.
        TxFrame assertFrame = new(FrameMode.Assert, flags: FrameFlags.None, Recipient,
            executionGasLimit: Eip8038Constants.ColdAccountAccess - 1, stateGasLimit: 0, UInt256.Zero, default);
        Transaction tx = FrameTx(nonce: 0, Frame(FrameMode.Default, target: Observer), SelfVerifyFrame(), assertFrame);

        (JsonDocument trace, TxFrameReceipt[] receipts) = TraceCall(tx, withLog: true, mux: mux, throughReceipts: true);
        using JsonDocument document = trace;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.GetProperty("error").GetString(), Is.EqualTo("ASSERT frame reverted"));
            Assert.That(document.RootElement.GetProperty("calls").GetArrayLength(), Is.EqualTo(3));
            Assert.That(TxFrameReceipt.ConcatLogs(receipts), Has.Length.EqualTo(1),
                "the prefix's log outlives the revert, so the receipt still carries it");
            Assert.That(CountLogs(document.RootElement), Is.EqualTo(TxFrameReceipt.ConcatLogs(receipts).Length),
                "the trace's logs are the receipt's logs through a transaction-level failure too");
        }
    }

    /// <summary>The validation-prefix simulation reports an empty receipt set, which pins no frame's outcome
    /// and so must not settle the result against a later real one.</summary>
    [Test]
    public void ReportFrameTxReceipt_AfterAnEmptyReport_StillBuildsFromTheRealOne()
    {
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        GethTraceOptions options = GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer };
        using NativeCallTracer callTracer = new(tx, Spec, options);

        callTracer.ReportFrameTxReceipt(Sender, []);
        callTracer.ReportFrameEnd(0, null);
        callTracer.ReportFrameEnd(1, null);
        callTracer.ReportFrameTxReceipt(Sender, [
            new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 21_000, 0, []),
            new TxFrameReceipt(TxFrameReceipt.StatusSuccess, 21_000, 0, [])]);

        using GethLikeTxTrace trace = callTracer.BuildResult();
        using JsonDocument document = JsonDocument.Parse(
            JsonSerializer.Serialize(trace.CustomTracerResult?.Value, EthereumJsonSerializer.JsonOptions));

        Assert.That(document.RootElement.GetProperty("calls").GetArrayLength(), Is.EqualTo(2),
            "the empty report must not freeze the trace into the no-receipts shape");
    }

    /// <summary>The tracing RPCs reach the call tracer through the receipts tracer and the cancellation
    /// wrapper, so that is the chain the per-frame reports have to survive.</summary>
    [Test]
    public void Execute_FrameTxTracedThroughTheReceiptsTracer_KeepsEveryFrame()
    {
        _stateProvider.CreateAccount(Sender, 1.Ether);
        DeployContract(Observer, Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        // A codeless VERIFY target runs the default code without entering the VM, so only the frame
        // reports can place it in the trace.
        Transaction tx = ProvedFrameTx(nonce: 0, TestItem.PrivateKeyA, DefaultCodeVerifyFrame(), Frame(FrameMode.Sender, target: Observer));

        using JsonDocument document = TraceThroughReceiptsTracer(tx);
        JsonElement frames = document.RootElement.GetProperty("calls");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames.GetArrayLength(), Is.EqualTo(3), "the frame reports have to reach the call tracer");
            Assert.That(frames[1].GetProperty("to").GetString(), Is.EqualTo(Sender.ToString()));
            Assert.That(frames[2].GetProperty("to").GetString(), Is.EqualTo(Observer.ToString()));
        }
    }

    [Test]
    public void Execute_FrameTxTracedWithJavaScript_PreservesTheTransactionError([Values] bool earlierRevert, [Values] bool assertionReverts,
        [Values] bool inWorker)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] revert = Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done;
        byte[] success = Prepare.EvmCode.Op(Instruction.STOP).Done;
        DeployContract(Observer, earlierRevert ? revert : success);
        DeployContract(Recipient, assertionReverts ? revert : success);
        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Assert, target: Recipient));
        GethTraceOptions options = GethTraceOptions.Default with
        {
            Tracer = "{fault:function(){},result:function(ctx){return ctx.error || '';}}"
        };
        using JsonDocument document = inWorker
            ? TraceThroughJavaScriptWorker(tx, options, out TxReceipt receipt)
            : TraceThroughReceiptsTracer(tx, options, baseFeePerGas: 0, out receipt);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.StatusCode, Is.EqualTo(earlierRevert || assertionReverts ? StatusCode.Failure : StatusCode.Success));
            Assert.That(document.RootElement.GetString(), Is.EqualTo(assertionReverts ? "ASSERT frame reverted" : earlierRevert ? "frame failed" : ""));
        }
    }

    /// <summary>The tracer outputs that carry a frame transaction's transaction-level status.</summary>
    public enum FrameTxStatusConsumer
    {
        CallTracer,
        StructLogger,
        JavaScriptTracer,
        Simulate
    }

    /// <summary>The processor marks every included frame transaction successful, so a tracer has to be given the
    /// status the receipt derives from the frames, and simulate the receipt's logs rather than those emitted by a
    /// frame an atomic batch later unrolled.</summary>
    [Test]
    public void Execute_FrameTxTracedThroughTheReceiptsTracer_ReportsTheReceiptStatus([Values] FrameTxStatusConsumer consumer, [Values] bool batchFails)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, LogEmitter(7));
        DeployContract(Observer, batchFails
            ? Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done
            : Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Recipient),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Default, target: Recipient));
        tx.Hash = tx.CalculateHash();

        (bool failed, int? logCount, TxReceipt receipt) = TraceStatus(tx, consumer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.StatusCode, Is.EqualTo(batchFails ? StatusCode.Failure : StatusCode.Success));
            Assert.That(receipt.Logs, Has.Length.EqualTo(batchFails ? 1 : 2), "an unrolled frame's log leaves the receipt");
            Assert.That(failed, Is.EqualTo(batchFails), "the traced status must be the receipt's");
            if (logCount is not null)
            {
                Assert.That(logCount, Is.EqualTo(receipt.Logs!.Length), "the simulated logs must be the receipt's");
            }
        }
    }

    /// <summary>Without EIP-7708, simulate synthesises transfer logs as values move, so a frame an atomic batch
    /// unrolled would keep its transfer while the receipt drops everything else it did.</summary>
    [Test]
    public void Simulate_TraceTransfersOverAnUnrolledBatch_KeepsOnlyTheCommittedFramesTransfers([Values] bool batchFails)
    {
        _spec.IsEip7708Enabled = false;
        Address afterBatch = TestItem.AddressD;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, LogEmitter(7));
        DeployContract(Observer, batchFails
            ? Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done
            : Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(afterBatch, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Recipient, value: 1),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Sender, target: afterBatch, value: 2));
        tx.Hash = tx.CalculateHash();

        SimulateBlockTracer blockTracer = new(isTracingLogs: true, _specProvider);
        TxReceipt receipt = ProcessThroughReceiptsTracer(tx, _ => blockTracer);
        SimulateCallResult result = blockTracer.BuildResult().Single();
        blockTracer.ReapplyBlockHash(TestItem.KeccakH);

        LogEntry[] expected = batchFails
            ? [TransferLog.CreateSimulateTransfer(Sender, afterBatch, 2)]
            : [TransferLog.CreateSimulateTransfer(Sender, Recipient, 1), receipt.Logs![0], TransferLog.CreateSimulateTransfer(Sender, afterBatch, 2)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.StatusCode, Is.EqualTo(batchFails ? StatusCode.Failure : StatusCode.Success));
            Assert.That(result.FrameResults, Has.Length.EqualTo(4));
            Assert.That(result.FrameResults!.Select(static frame => frame.Logs.Count),
                Is.EqualTo(batchFails ? new[] { 0, 0, 0, 1 } : new[] { 0, 2, 0, 1 }));
            Assert.That(result.FrameResults!.SelectMany(static frame => frame.Logs).Select(static log => log.LogIndex),
                Is.EqualTo(result.Logs.Select(static log => log.LogIndex)));
            Assert.That(result.Logs.Select(static log => log.LogIndex), Is.EqualTo(Enumerable.Range(0, expected.Length).Select(static i => (ulong)i)),
                "an unrolled frame's logs give their indices back, as in the receipt");
            Assert.That(result.FrameResults!.SelectMany(static frame => frame.Logs).Select(static log => log.BlockHash),
                Has.All.EqualTo(TestItem.KeccakH), "the processed block's hash must reach the per-frame logs");
            Assert.That(result.Logs.Select(static log => $"{log.Address}:{log.Topics[^1]}"),
                Is.EqualTo(expected.Select(static log => $"{log.Address}:{log.Topics[^1]}")),
                "the committed frames' transfers and logs, in emission order");
        }
    }

    /// <summary>A failed frame transaction fails on its first failed frame, so simulate must report that frame's
    /// error: not a later frame's, and not a later successful frame's inner revert.</summary>
    [TestCase(false, EvmExceptionType.OutOfGas, TestName = "Simulate_BatchOutOfGasBeforeAnInnerRevert_ReportsTheFailedFramesError")]
    [TestCase(true, EvmExceptionType.Revert, TestName = "Simulate_RevertBeforeALaterOutOfGasFrame_ReportsTheFirstFailedFramesError")]
    public void Simulate_FailedFrameTransaction_ReportsTheFirstFailedFramesError(bool revertFirst, EvmExceptionType expected)
    {
        Address afterBatch = TestItem.AddressD;
        Address reverter = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Observer, Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done);
        DeployContract(reverter, RevertWithWord(0xbb));
        DeployContract(afterBatch, Prepare.EvmCode.Call(reverter, 50_000).Op(Instruction.STOP).Done);

        Transaction tx = revertFirst
            ? FrameTx(nonce: 0,
                SelfVerifyFrame(),
                Frame(FrameMode.Sender, target: reverter),
                Frame(FrameMode.Sender, target: Observer))
            : FrameTx(nonce: 0,
                SelfVerifyFrame(),
                Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Recipient),
                Frame(FrameMode.Sender, target: Observer),
                Frame(FrameMode.Default, target: afterBatch));
        tx.Hash = tx.CalculateHash();

        SimulateBlockTracer blockTracer = new(isTracingLogs: false, _specProvider);
        ProcessThroughReceiptsTracer(tx, _ => blockTracer);
        SimulateCallResult result = blockTracer.BuildResult().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(StatusCode.Failure));
            Assert.That(result.Error!.EvmException, Is.EqualTo(expected));
            Assert.That(result.Error.Message, Is.EqualTo(expected == EvmExceptionType.Revert
                ? "execution reverted: frame failed"
                : expected.GetEvmExceptionDescription()));
            Assert.That(result.Error.Data, Is.EqualTo(revertFirst ? new UInt256(0xbb).ToBigEndian() : []),
                "the first failed frame's own output, not a later frame's inner revert data");
            Assert.That(result.ReturnData, Is.EqualTo(result.Error.Data));
        }
    }

    /// <summary>A failed <c>ASSERT</c> frame discards the body down to the validation prefix, so simulate keeps
    /// the prefix's log and drops the body's log and transfer, and names the assertion in its error.</summary>
    [Test]
    public void Simulate_AssertFrameRevertsOverALoggingPrefix_KeepsOnlyThePrefixLogs()
    {
        _spec.IsEip7708Enabled = false;
        Address reverter = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, LogEmitter(999));
        DeployContract(Recipient, LogEmitter(7));
        DeployContract(reverter, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        // The deploy frame opening the prefix is the one prefix frame that is not static, so it can log.
        Transaction tx = FrameTx(nonce: 0,
            Frame(FrameMode.Default, target: Observer),
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient, value: 1),
            Frame(FrameMode.Assert, target: reverter));
        tx.Hash = tx.CalculateHash();

        SimulateBlockTracer blockTracer = new(isTracingLogs: true, _specProvider);
        TxReceipt receipt = ProcessThroughReceiptsTracer(tx, _ => blockTracer);
        SimulateCallResult result = blockTracer.BuildResult().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.Logs, Has.Length.EqualTo(1), "only the prefix's log outlives the assertion");
            Assert.That(result.Logs.Select(static log => log.Address), Is.EqualTo(new[] { Observer }),
                "the body's log and transfer go with its state");
            Assert.That(result.Error!.EvmException, Is.EqualTo(EvmExceptionType.Revert));
            Assert.That(result.Error.Message, Is.EqualTo("execution reverted: ASSERT frame reverted"));
        }
    }

    /// <summary>A reverted inner call's state goes with it, so a committed frame's receipt drops the call's logs
    /// and simulate must drop the transfer it synthesised for the call's value too.</summary>
    [Test]
    public void Simulate_RevertedInnerValueCallInACommittedFrame_DropsItsTransferAndLog()
    {
        _spec.IsEip7708Enabled = false;
        Address reverter = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(reverter, Prepare.EvmCode
            .PushData(5).PushData(0).PushData(0).Op(Instruction.LOG1)
            .PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        DeployContract(Recipient, Prepare.EvmCode
            .CallWithValue(reverter, 100_000, 1)
            .PushData(7).PushData(0).PushData(0).Op(Instruction.LOG1)
            .Op(Instruction.STOP).Done, balance: 10);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));
        tx.Hash = tx.CalculateHash();

        SimulateBlockTracer blockTracer = new(isTracingLogs: true, _specProvider);
        TxReceipt receipt = ProcessThroughReceiptsTracer(tx, _ => blockTracer);
        SimulateCallResult result = blockTracer.BuildResult().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(receipt.Logs, Has.Length.EqualTo(1), "only the frame's own log is committed");
            Assert.That(result.Logs.Select(static log => $"{log.Address}:{log.Topics[^1]}"),
                Is.EqualTo(receipt.Logs!.Select(static log => $"{log.Address}:{log.Topics[^1]}")),
                "the reverted call's log and its transfer never happened");
        }
    }

    /// <summary>The processor reports no output for a frame transaction, so simulate has to carry the revert data
    /// of the frame it reports the error for: the first failed one.</summary>
    [Test]
    public void Simulate_FramesRevertingWithData_SurfacesTheFirstFailedFramesRevertData()
    {
        Address secondReverter = TestItem.AddressF;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, RevertWithWord(0xaa));
        DeployContract(secondReverter, RevertWithWord(0xbb));

        Transaction tx = FrameTx(nonce: 0,
            SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Observer),
            Frame(FrameMode.Sender, target: secondReverter));
        tx.Hash = tx.CalculateHash();

        SimulateBlockTracer blockTracer = new(isTracingLogs: false, _specProvider);
        ProcessThroughReceiptsTracer(tx, _ => blockTracer);
        SimulateCallResult result = blockTracer.BuildResult().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ReturnData, Is.EqualTo(new UInt256(0xaa).ToBigEndian()));
            Assert.That(result.FrameResults!.Select(static frame => frame.Status), Is.EqualTo(new ulong[] { 1, 0, 0 }));
            Assert.That(result.FrameResults![1].ReturnData, Is.EqualTo(new UInt256(0xaa).ToBigEndian()));
            Assert.That(result.FrameResults[2].ReturnData, Is.EqualTo(new UInt256(0xbb).ToBigEndian()));
            Assert.That(result.Error!.EvmException, Is.EqualTo(EvmExceptionType.Revert));
            Assert.That(result.Error.Data, Is.EqualTo(new UInt256(0xaa).ToBigEndian()));
        }
    }

    [Test]
    public void Simulate_FrameOutputs_IncludeSuccessRevertAndSkippedFrames([Values] bool fails)
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode
            .PushData(0xaa).PushData(0).Op(Instruction.MSTORE)
            .PushData(32).PushData(0).Op(Instruction.RETURN).Done);
        DeployContract(Observer, fails ? RevertWithWord(0xbb) : Prepare.EvmCode
            .PushData(0xbb).PushData(0).Op(Instruction.MSTORE)
            .PushData(32).PushData(0).Op(Instruction.RETURN).Done);

        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame(),
            Frame(FrameMode.Sender, target: Recipient),
            Frame(FrameMode.Sender, flags: FrameFlags.AtomicBatch, target: Observer),
            Frame(FrameMode.Sender, target: Recipient));
        tx.Hash = tx.CalculateHash();
        SimulateBlockTracer blockTracer = new(isTracingLogs: false, _specProvider);
        TxReceipt receipt = ProcessThroughReceiptsTracer(tx, _ => blockTracer);
        SimulateCallResult result = blockTracer.BuildResult().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ReturnData, Is.EqualTo(new UInt256(fails ? 0xbbUL : 0xaaUL).ToBigEndian()));
            Assert.That(result.FrameResults, Has.Length.EqualTo(4));
            Assert.That(result.FrameResults![0].ReturnData, Is.Empty);
            Assert.That(result.FrameResults[1].ReturnData, Is.EqualTo(new UInt256(0xaa).ToBigEndian()));
            Assert.That(result.FrameResults[2].ReturnData, Is.EqualTo(new UInt256(0xbb).ToBigEndian()));
            Assert.That(result.FrameResults[3].ReturnData, Is.EqualTo(fails ? [] : new UInt256(0xaa).ToBigEndian()));
            for (int i = 0; i < result.FrameResults.Length; i++)
            {
                Facade.Proxy.Models.Simulate.FrameResult frame = result.FrameResults[i];
                TxFrameReceipt frameReceipt = receipt.FrameReceipts![i];
                Assert.That(frame.Status, Is.EqualTo(frameReceipt.Status));
                Assert.That(frame.GasUsed, Is.EqualTo(frameReceipt.GasUsed));
                Assert.That(frame.ExecutionGasUsed, Is.EqualTo(frameReceipt.ExecutionGasUsed));
                Assert.That(frame.StateGasUsed, Is.EqualTo(frameReceipt.StateGasUsed));
            }
        }
    }

    private static byte[] RevertWithWord(UInt256 word) => Prepare.EvmCode
        .PushData(word).PushData(0).Op(Instruction.MSTORE)
        .PushData(32).PushData(0).Op(Instruction.REVERT).Done;

    /// <summary>Runs <paramref name="tx"/> through the receipts tracer under <paramref name="consumer"/>,
    /// returning whether it reported a failure, the logs it reported when it reports any, and the receipt.</summary>
    private (bool Failed, int? LogCount, TxReceipt Receipt) TraceStatus(Transaction tx, FrameTxStatusConsumer consumer)
    {
        switch (consumer)
        {
            case FrameTxStatusConsumer.CallTracer:
                {
                    using JsonDocument document = TraceThroughReceiptsTracer(tx,
                    GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer }, baseFeePerGas: 0, out TxReceipt receipt);
                    return (document.RootElement.TryGetProperty("error", out _), null, receipt);
                }
            case FrameTxStatusConsumer.StructLogger:
                {
                    GethLikeBlockMemoryTracer blockTracer = new(GethTraceOptions.Default);
                    TxReceipt receipt = ProcessThroughReceiptsTracer(tx, _ => blockTracer);
                    using GethLikeTxTrace trace = blockTracer.BuildResult().Single();
                    return (trace.Failed, null, receipt);
                }
            case FrameTxStatusConsumer.JavaScriptTracer:
                {
                    GethTraceOptions options = GethTraceOptions.Default with
                    {
                        Tracer = "{ step: function(log, db) { }, fault: function(log, db) { }, result: function(ctx, db) { return ctx.error !== undefined; } }"
                    };
                    GethLikeBlockJavaScriptTracer? blockTracer = null;
                    try
                    {
                        TxReceipt receipt = ProcessThroughReceiptsTracer(tx, state => blockTracer = new GethLikeBlockJavaScriptTracer(state, Spec, options));
                        using GethLikeTxTrace trace = blockTracer!.BuildResult().Single();
                        return (JsonSerializer.Serialize(trace.CustomTracerResult?.Value) == "true", null, receipt);
                    }
                    finally
                    {
                        blockTracer?.Dispose();
                    }
                }
            default:
                {
                    SimulateBlockTracer blockTracer = new(isTracingLogs: false, _specProvider);
                    TxReceipt receipt = ProcessThroughReceiptsTracer(tx, _ => blockTracer);
                    SimulateCallResult result = blockTracer.BuildResult().Single();
                    return (result.Status == StatusCode.Failure, result.Logs.Count, receipt);
                }
        }
    }

    /// <summary>A frame transaction has no <c>to</c> and creates nothing: prestateTracer has to record every
    /// frame target and the payer, whose storage and fee charge it otherwise misses or crashes on.</summary>
    [Test]
    public void Execute_FrameTxTracedWithPrestateTracer_RecordsFrameTargetsAndPayer([Values] FramePayer framePayer, [Values] bool diffMode, [Values(0, 1)] int baseFeePerGas)
    {
        Address sponsor = TestItem.AddressF;
        Address storageHelper = TestItem.AddressD;
        DeployContract(Observer, Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);
        // CALLER is ENTRY_POINT in a DEFAULT frame, which only an opcode like this BALANCE touches.
        DeployContract(storageHelper, Prepare.EvmCode
            .Op(Instruction.CALLER).Op(Instruction.BALANCE).Op(Instruction.POP)
            .PushData(1).Op(Instruction.SLOAD).Op(Instruction.POP)
            .PushData(7).PushData(1).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);

        Transaction tx;
        if (framePayer != FramePayer.Sender)
        {
            DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
            // A codeless sponsor approves through the default code, which never enters the VM.
            DeployContract(sponsor, framePayer == FramePayer.Sponsor ? ApproveCode(FrameFlags.ApprovePayment) : [], 1.Ether);
            TxFrame[] frames =
            [
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
                framePayer == FramePayer.CodelessSponsor
                    ? DefaultCodeVerifyFrame(FrameFlags.ApprovePayment, sponsor)
                    : new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, gasLimit: 200_000, UInt256.Zero, default),
                Frame(FrameMode.Sender, target: Observer),
                Frame(FrameMode.Default, target: storageHelper),
            ];
            tx = framePayer == FramePayer.CodelessSponsor ? ProvedFrameTx(nonce: 0, TestItem.PrivateKeyF, frames) : FrameTx(nonce: 0, frames);
        }
        else
        {
            DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
            tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer), Frame(FrameMode.Default, target: storageHelper));
        }

        Address payer = framePayer == FramePayer.Sender ? Sender : sponsor;

        using JsonDocument document = TraceThroughReceiptsTracer(tx, PrestateOptions(diffMode), (UInt256)baseFeePerGas, out TxReceipt receipt);
        JsonElement root = document.RootElement;
        JsonElement pre = diffMode ? root.GetProperty("pre") : root;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pre.TryGetProperty(ContractAddress.From(Sender, 0).ToString(), out _), Is.False,
                "a frame transaction creates no contract");
            Assert.That(PrestateBalance(pre, payer.ToString()), Is.EqualTo((BigInteger)1.Ether), "the payer's balance before approval charged it");

            if (diffMode)
            {
                JsonElement post = root.GetProperty("post");
                Assert.That(PrestateSlot(post, Observer, 0), Is.EqualTo(StorageWord(42)));
                Assert.That(PrestateSlot(post, storageHelper, 1), Is.EqualTo(StorageWord(7)));

                BigInteger burnt = (BigInteger)baseFeePerGas * receipt.GasUsed;
                Assert.That(PrestateBalanceDelta(pre, post), Is.EqualTo(-burnt),
                    "the payer's debit has to balance the beneficiary's credit and the burn");
            }
            else
            {
                Assert.That(PrestateSlot(pre, Observer, 0), Is.EqualTo(StorageWord(0)));
                Assert.That(PrestateSlot(pre, storageHelper, 1), Is.EqualTo(StorageWord(0)));
                Assert.That(pre.TryGetProperty(Beneficiary.ToString(), out _), Is.True);
                Assert.That(pre.TryGetProperty(Eip8141Constants.EntryPointAddress.ToString(), out _), Is.True);
            }
        }
    }

    /// <summary>A frame entering an EIP-7702-delegated target runs the delegate's code without a CALL, so prestateTracer
    /// has to resolve the designation up front, as it does for a legacy transaction's <c>to</c>.</summary>
    [Test]
    public void Execute_FrameTargetingDelegatedAccountTracedWithPrestateTracer_RecordsTheDelegate([Values] bool diffMode, [Values] bool delegatedSender)
    {
        _spec = new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true };
        _specProvider = new TestSpecProvider(_spec);
        _transactionProcessor = BuildProcessor(_stateProvider, new EthereumCodeInfoRepository(_stateProvider));

        byte[] delegateCode;
        Transaction tx;
        if (delegatedSender)
        {
            // A target-less frame enters the sender, here an EOA delegating its approval code.
            delegateCode = ApproveCode(FrameFlags.ApproveExecutionAndPayment);
            DeploySmartSender([.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]);
            DeployContract(Recipient, delegateCode);
            tx = FrameTx(nonce: 0, SelfVerifyFrame());
        }
        else
        {
            delegateCode = Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done;
            DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
            DeployContract(Recipient, delegateCode);
            DeployContract(Observer, [.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]);
            tx = FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        }

        using JsonDocument document = TraceThroughReceiptsTracer(tx, PrestateOptions(diffMode), baseFeePerGas: 0, out TxReceipt receipt);
        JsonElement root = document.RootElement;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipt.StatusCode, Is.EqualTo(StatusCode.Success));
            if (diffMode)
            {
                if (!delegatedSender)
                    Assert.That(PrestateSlot(root.GetProperty("post"), Observer, 0), Is.EqualTo(StorageWord(42)));
                Assert.That(root.GetProperty("pre").TryGetProperty(Recipient.ToString(), out _), Is.False);
            }
            else
            {
                Assert.That(root.TryGetProperty(Recipient.ToString(), out JsonElement delegateAccount)
                    ? delegateAccount.GetProperty("code").GetString() : null, Is.EqualTo(delegateCode.ToHexString(true)), "the delegate's code ran");
            }
        }
    }

    /// <summary>With a keyed nonce set, approval consumes the sender's nonce through <c>NONCE_MANAGER</c> storage
    /// outside the VM, leaving the account nonce untouched.</summary>
    [Test]
    public void Execute_KeyedNonceFrameTxTracedWithPrestateTracer_RecordsTheConsumedSlots([Values] bool diffMode, [Values] bool keysUsedBefore)
    {
        UInt256[] keys = [1, 2];
        ulong nonce = keysUsedBefore ? 1UL : 0UL;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        if (keysUsedBefore)
        {
            Transaction first = FrameTx(nonce: 0, KeyedSelfVerifyFrame(keys.Length));
            first.NonceKeys = keys;
            Assert.That(Process(first).TransactionExecuted, Is.True);
        }

        Transaction tx = FrameTx(nonce, KeyedSelfVerifyFrame(keysUsedBefore ? 0 : keys.Length));
        tx.NonceKeys = keys;

        using JsonDocument document = TraceThroughReceiptsTracer(tx, PrestateOptions(diffMode, includeEmpty: false), baseFeePerGas: 0, out _);
        JsonElement root = document.RootElement;
        JsonElement pre = diffMode ? root.GetProperty("pre") : root;

        using (Assert.EnterMultipleScope())
        {
            foreach (UInt256 key in keys)
            {
                UInt256 slot = KeyedNonceManager.StorageSlot(Sender, key).Index;
                // diffMode leaves zero-valued slots out of pre, as for any other storage.
                if (!diffMode || keysUsedBefore)
                    Assert.That(PrestateSlot(pre, Eip8250Constants.NonceManagerAddress, slot), Is.EqualTo(StorageWord(nonce)), $"key {key} before");
                if (diffMode)
                    Assert.That(PrestateSlot(root.GetProperty("post"), Eip8250Constants.NonceManagerAddress, slot), Is.EqualTo(StorageWord(nonce + 1)), $"key {key} after");
            }

            if (diffMode)
            {
                Assert.That(root.GetProperty("post").TryGetProperty(Sender.ToString(), out JsonElement senderPost)
                    && senderPost.TryGetProperty("nonce", out _), Is.False, "a keyed nonce set leaves the account nonce alone");
            }
        }
    }

    [Test]
    public void Execute_RecentRootVerifyFrameTracedWithPrestateTracer_RecordsTheReferencedCells()
    {
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        (ValueHash256 sourceId, ulong slot, ValueHash256 root) = CommitReference(ReferencedSlot);
        StorageCell cell = RecentRootStore.ReferenceCell(sourceId, slot);
        UInt256 entry = RecentRootStore.EntryHash(sourceId, slot, root).ToUInt256();

        Transaction tx = FrameTx(nonce: 0, RecentRootVerifyFrame((sourceId, slot, root)), SelfVerifyFrame());

        using JsonDocument document = TraceThroughReceiptsTracer(tx, PrestateOptions(diffMode: false), baseFeePerGas: 0, out _, slotNumber: HeadSlot);

        Assert.That(PrestateSlot(document.RootElement, Eip8272Constants.RecentRootAddress, cell.Index), Is.EqualTo(StorageWord(entry)));
    }

    /// <summary>A deploy frame CREATE2-ing a sender that already holds its funds creates the code, not the account,
    /// so diffMode has to keep the payer's pre balance for the fee debit to balance.</summary>
    [Test]
    public void Execute_DeployFrameCreatingAFundedSenderTracedWithPrestateTracer_KeepsThePayerPrestate([Values(0, 1)] int baseFeePerGas)
    {
        Address factory = TestItem.AddressF;
        byte[] senderInit = Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        byte[] salt = new byte[32];
        Address smartSender = ContractAddress.From(factory, salt, senderInit);
        DeployContract(factory, Prepare.EvmCode.Create2(senderInit, salt, UInt256.Zero).Op(Instruction.POP).Op(Instruction.STOP).Done);
        _stateProvider.CreateAccount(smartSender, 1.Ether);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Default, 0, factory, executionGasLimit: 1_000_000,
                stateGasLimit: (ulong)(GasCostOf.NewAccountState + GasCostOf.CodeDepositState * senderInit.Length), UInt256.Zero, default),
            SelfVerifyFrame());
        tx.SenderAddress = smartSender;

        using JsonDocument document = TraceThroughReceiptsTracer(tx, PrestateOptions(diffMode: true), (UInt256)baseFeePerGas, out TxReceipt receipt);
        JsonElement pre = document.RootElement.GetProperty("pre");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pre.TryGetProperty(smartSender.ToString(), out _), Is.True, "the sender existed before the transaction");
            Assert.That(PrestateBalanceDelta(pre, document.RootElement.GetProperty("post")), Is.EqualTo(-(BigInteger)baseFeePerGas * receipt.GasUsed));
        }
    }

    private static GethTraceOptions PrestateOptions(bool diffMode, bool includeEmpty = true) => GethTraceOptions.Default with
    {
        Tracer = NativePrestateTracer.PrestateTracer,
        TracerConfig = JsonSerializer.Deserialize<JsonElement>($$"""{"diffMode":{{(diffMode ? "true" : "false")}},"includeEmpty":{{(!diffMode && includeEmpty ? "true" : "false")}}}""")
    };

    private static BigInteger PrestateBalance(JsonElement state, string address) =>
        BigInteger.Parse("0" + state.GetProperty(address).GetProperty("balance").GetString()![2..], NumberStyles.AllowHexSpecifier);

    private static string? PrestateSlot(JsonElement state, Address address, in UInt256 slot) =>
        state.GetProperty(address.ToString()).GetProperty("storage").GetProperty(StorageWord(slot)).GetString();

    private static string StorageWord(in UInt256 value) => value.ToBigEndian().ToHexString(true);

    /// <summary>Σ balance changes across a diffMode trace: an account missing from pre was created at zero, and one
    /// missing from post, or without a post balance, kept its pre balance.</summary>
    private static BigInteger PrestateBalanceDelta(JsonElement pre, JsonElement post)
    {
        BigInteger balanceDelta = 0;
        foreach (JsonProperty account in pre.EnumerateObject())
        {
            if (!post.TryGetProperty(account.Name, out JsonElement after) || !after.TryGetProperty("balance", out _)) continue;
            balanceDelta += PrestateBalance(post, account.Name) - PrestateBalance(pre, account.Name);
        }

        foreach (JsonProperty account in post.EnumerateObject())
        {
            if (!pre.TryGetProperty(account.Name, out _) && account.Value.TryGetProperty("balance", out _))
                balanceDelta += PrestateBalance(post, account.Name);
        }

        return balanceDelta;
    }

    public enum FramePayer
    {
        Sender,
        Sponsor,
        CodelessSponsor
    }

    /// <summary>The pre-dispatch exits of <c>ExecuteFrame</c>, each of which ends a frame without entering the VM.</summary>
    public enum PreDispatchExit
    {
        EntryAccessCharge,
        ValueTransfer,
        EntryStateCharge,
        DelegationCharge
    }

    /// <summary>A <c>SENDER</c> frame taking <paramref name="exit"/>, with the state it needs deployed.</summary>
    private TxFrame UndispatchedFrame(PreDispatchExit exit, out Address target)
    {
        target = exit == PreDispatchExit.EntryStateCharge ? TestItem.AddressF : Observer;
        switch (exit)
        {
            case PreDispatchExit.EntryAccessCharge:
                DeployContract(target, Prepare.EvmCode.Op(Instruction.STOP).Done);
                return new TxFrame(FrameMode.Sender, flags: FrameFlags.None, target,
                    executionGasLimit: Eip8038Constants.ColdAccountAccess - 1, stateGasLimit: 0, UInt256.Zero, default);
            case PreDispatchExit.ValueTransfer:
                DeployContract(target, Prepare.EvmCode.Op(Instruction.STOP).Done);
                return Frame(FrameMode.Sender, target: target, value: 2.Ether);
            case PreDispatchExit.EntryStateCharge:
                // A value transfer to a dead account owes the new-account state cost, which the frame refuses to fund.
                return Frame(FrameMode.Sender, target: target, value: 1, stateGasLimit: 0);
            default:
                DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);
                DeployContract(target, [.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]);
                return new TxFrame(FrameMode.Sender, flags: FrameFlags.None, target,
                    gasLimit: Eip8038Constants.ColdAccountAccess, UInt256.Zero, default);
        }
    }

    private static byte[] LogEmitter(UInt256 topic) => Prepare.EvmCode
        .PushData(topic).PushData(0).PushData(0).Op(Instruction.LOG1)
        .Op(Instruction.STOP).Done;

    private static ulong HexValue(JsonElement callFrame, string property) =>
        Convert.ToUInt64(callFrame.GetProperty(property).GetString()![2..], 16);

    private static int CountLogs(JsonElement callFrame)
    {
        int count = callFrame.TryGetProperty("logs", out JsonElement logs) ? logs.GetArrayLength() : 0;
        if (callFrame.TryGetProperty("calls", out JsonElement calls))
        {
            foreach (JsonElement child in calls.EnumerateArray())
            {
                count += CountLogs(child);
            }
        }

        return count;
    }

    /// <summary>Runs <paramref name="tx"/> under <c>callTracer</c>, returning the serialized trace and the
    /// per-frame receipts the processor reported alongside it.</summary>
    private (JsonDocument Trace, TxFrameReceipt[] Receipts) TraceCall(Transaction tx, bool onlyTopCall = false, bool withLog = false, bool mux = false, bool throughReceipts = false)
    {
        string config = $$"""{"onlyTopCall":{{(onlyTopCall ? "true" : "false")}},"withLog":{{(withLog ? "true" : "false")}}}""";
        GethTraceOptions options = GethTraceOptions.Default with
        {
            Tracer = NativeCallTracer.CallTracer,
            TracerConfig = JsonSerializer.Deserialize<JsonElement>(config)
        };

        if (!throughReceipts)
        {
            NativeCallTracer callTracer = new(tx, Spec, options);
            FrameReceiptTracer receipts = new();
            using CompositeTxTracer tracer = new(callTracer, receipts);
            Assert.That(ProcessTraced(tx, tracer).TransactionExecuted, Is.True);
            using GethLikeTxTrace result = callTracer.BuildResult();
            return (JsonDocument.Parse(JsonSerializer.Serialize(result.CustomTracerResult?.Value, EthereumJsonSerializer.JsonOptions)),
                receipts.FrameReceipts!);
        }

        if (mux)
        {
            options = options with
            {
                Tracer = "muxTracer",
                TracerConfig = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement>
                {
                    [NativeCallTracer.CallTracer] = options.TracerConfig!.Value,
                    [NativePrestateTracer.PrestateTracer] = JsonSerializer.Deserialize<JsonElement>("{}")
                })
            };
        }

        JsonDocument trace = TraceThroughReceiptsTracer(tx, options, baseFeePerGas: 0, out TxReceipt receipt);
        if (mux)
        {
            using JsonDocument muxTrace = trace;
            trace = JsonDocument.Parse(muxTrace.RootElement.GetProperty(NativeCallTracer.CallTracer).GetRawText());
        }
        return (trace, receipt.FrameReceipts!);
    }

    /// <summary>Runs <paramref name="tx"/> under <c>callTracer</c> through the chain the tracing RPCs build —
    /// the receipts tracer over the cancellable native block tracer — and returns the serialized trace.</summary>
    private JsonDocument TraceThroughReceiptsTracer(Transaction tx) =>
        TraceThroughReceiptsTracer(tx, GethTraceOptions.Default with { Tracer = NativeCallTracer.CallTracer }, baseFeePerGas: 0, out _);

    private JsonDocument TraceThroughReceiptsTracer(Transaction tx, GethTraceOptions options, UInt256 baseFeePerGas, out TxReceipt receipt, ulong? slotNumber = null)
    {
        IBlockTracer<GethLikeTxTrace>? blockTracer = null;
        receipt = ProcessThroughReceiptsTracer(tx, tracedState => blockTracer = GethStyleTracer.CreateOptionsTracer(
            Build.A.Block.WithNumber(1).TestObject.Header, options, tracedState, _specProvider), baseFeePerGas, slotNumber);

        using IDisposable? cleanup = blockTracer as IDisposable;
        using GethLikeTxTrace trace = blockTracer!.BuildResult().Single();
        return JsonDocument.Parse(JsonSerializer.Serialize(trace.CustomTracerResult?.Value, EthereumJsonSerializer.JsonOptions));
    }

    /// <summary>Runs <paramref name="tx"/> under the JavaScript tracer of <paramref name="options"/> through the receipts
    /// tracer, with the script run by a worker served over pipes in this process, and returns the serialized trace.</summary>
    private JsonDocument TraceThroughJavaScriptWorker(Transaction tx, GethTraceOptions options, out TxReceipt receipt)
    {
        GethLikeBlockJavaScriptTracer? blockTracer = null;
        receipt = ProcessThroughReceiptsTracer(tx,
            tracedState => blockTracer = new GethLikeBlockJavaScriptTracer(tracedState, Spec, options, StartInProcessWorker));

        using GethLikeBlockJavaScriptTracer tracer = blockTracer!;
        using GethLikeTxTrace trace = tracer.BuildResult().Single();
        return JsonDocument.Parse(JsonSerializer.Serialize(trace.CustomTracerResult?.Value, EthereumJsonSerializer.JsonOptions));
    }

    private static JavaScriptTracerWorker StartInProcessWorker(CancellationToken _)
    {
        Pipe toWorker = new();
        Pipe fromWorker = new();
        Stream workerInput = toWorker.Reader.AsStream();
        Stream workerOutput = fromWorker.Writer.AsStream();
        Thread worker = new(() =>
        {
            using (workerInput)
            using (workerOutput)
            {
                JavaScriptTracerWorker.Run(workerInput, workerOutput);
            }
        })
        { IsBackground = true };
        worker.Start();
        return JavaScriptTracerWorker.Connect(fromWorker.Reader.AsStream(), toWorker.Writer.AsStream());
    }

    /// <summary>Runs <paramref name="tx"/> through the receipts tracer over the cancellable block tracer
    /// <paramref name="createBlockTracer"/> builds on the traced state, and returns the built receipt.</summary>
    private TxReceipt ProcessThroughReceiptsTracer(Transaction tx, Func<IWorldState, IBlockTracer> createBlockTracer,
        UInt256 baseFeePerGas = default, ulong? slotNumber = null)
    {
        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();
        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(baseFeePerGas)
            .WithBeneficiary(Beneficiary)
            .WithTransactions(tx)
            .WithSlotNumber(slotNumber)
            .WithGasLimit(30_000_000).TestObject;

        using BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.SetOtherTracer(createBlockTracer(tracedState).WithCancellation(CancellationToken.None));
        receiptsTracer.StartNewBlockTrace(block);
        receiptsTracer.StartNewTxTrace(tx);
        Assert.That(tracedProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), receiptsTracer).TransactionExecuted, Is.True);
        receiptsTracer.EndTxTrace();
        receiptsTracer.EndBlockTrace();
        return receiptsTracer.LastReceipt;
    }
}
