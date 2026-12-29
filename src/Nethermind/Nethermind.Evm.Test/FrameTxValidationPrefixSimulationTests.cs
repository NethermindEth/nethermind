// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Crypto;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Crypto;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>EIP-8141 in-pool validation-prefix simulation: the processor's
/// <see cref="ExecutionOptions.FrameValidationPrefixOnly"/> path and <see cref="FrameTxValidationTracer"/>.</summary>
[TestFixture]
public class FrameTxValidationPrefixSimulationTests
{
    private ISpecProvider _specProvider = null!;
    private ITransactionProcessor _transactionProcessor = null!;
    private EthereumVirtualMachine _virtualMachine = null!;
    private IWorldState _stateProvider = null!;
    private IDisposable _worldStateCloser = null!;
    private IReleaseSpec Spec => _specProvider.GenesisSpec;

    private const string OutOfGasHalt = "a call halted exceptionally with OutOfGas in the validation prefix";
    private const string StackUnderflowHalt = "a call halted exceptionally with StackUnderflow in the validation prefix";
    private const string BadInstructionHalt = "a call halted exceptionally with BadInstruction in the validation prefix";
    private static readonly Address Sender = TestItem.AddressA;
    private static readonly Address Sponsor = TestItem.AddressD;
    private static readonly Address Factory = Eip8141Constants.Eip7997FactoryAddress;
    private static readonly Address Beneficiary = TestItem.AddressE;
    private static readonly Address IdentityPrecompile = Address.FromNumber(4);
    private static readonly byte[] Salt = new byte[32];

    [SetUp]
    public void Setup()
    {
        _stateProvider = TestWorldStateFactory.CreateForTest();
        _worldStateCloser = _stateProvider.BeginScope(IWorldState.PreGenesis);
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8272Enabled = true });
    }

    private void UseSpec(IReleaseSpec spec)
    {
        _specProvider = new TestSpecProvider(spec);
        EthereumCodeInfoRepository codeInfoRepository = new(_stateProvider);
        _virtualMachine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        _transactionProcessor = new EthereumTransactionProcessor(BlobBaseFeeCalculator.Instance, _specProvider, _stateProvider, _virtualMachine, codeInfoRepository, LimboLogs.Instance);
    }

    [TearDown]
    public void TearDown() => _worldStateCloser?.Dispose();

    [Test]
    public void Simulate_DeployedCodeSenderApprovesExecutionAndPayment_ResolvesSenderAsPayer()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Violated, Is.False);
            Assert.That(tracer.Payer, Is.EqualTo(Sender));
            // The simulation must not mutate canonical state.
            Assert.That(_stateProvider.GetNonce(Sender), Is.EqualTo(0UL));
            Assert.That(_stateProvider.GetBalance(Sender), Is.EqualTo(1.Ether));
        }
    }

    [Test]
    public void Simulate_DeployedCodeSponsorPaysAfterExecutionApproval_ResolvesSponsorAsPayer()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        DeployContract(Sponsor, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default),
            // An execution frame after the prefix: simulation must halt before reaching it.
            new TxFrame(FrameMode.Sender, flags: FrameFlags.None, target: TestItem.AddressC, gasLimit: 200_000, UInt256.Zero, default));

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Violated, Is.False);
            Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
        }
    }

    private static IEnumerable<TestCaseData> UnrecognizedPrefixCases()
    {
        TxFrame extraVerify = new(FrameMode.Verify, flags: FrameFlags.None, TestItem.AddressC, gasLimit: 200_000, UInt256.Zero, default);
        TxFrame deploy = DeployFrame([]);
        TxFrame trailingVerify = new(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default);

        yield return new TestCaseData(new[] { extraVerify, SelfVerifyFrame(), trailingVerify }, true)
            .SetName("Simulate_ExtraLeadingVerifyFrame_ResolvesPayerBehindAnUnrecognizedLayout");
        // The prefix admits one opening deploy frame, and only ahead of a VERIFY frame.
        yield return new TestCaseData(new[] { deploy, deploy, SelfVerifyFrame(), trailingVerify }, false)
            .SetName("Simulate_SecondLeadingDeployFrame_EndsThePrefixBeforeAnyPayer");
    }

    // Direct simulation remains independent of public-pool grammar admission, so standalone callers
    // still need the conservative trailing-VERIFY predicate for layouts the pool rejects earlier.
    [TestCaseSource(nameof(UnrecognizedPrefixCases))]
    public void Simulate_LayoutOutsideTheRecognizedGrammar_ResolvesAPayerOnlyFromALeadingVerifyRun(TxFrame[] frames, bool expectedPayer)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0, frames);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(expectedPayer), result.ErrorDescription);
            Assert.That(tracer.Payer, expectedPayer ? Is.EqualTo(Sender) : Is.Null);
            Assert.That(FrameTxValidation.HasVerifyFrameAfterPrefix(tx), Is.True,
                "the standalone predicate must detect the trailing VERIFY frame the simulation never reaches");
        }
    }

    private static IEnumerable<TestCaseData> PrefixVerdictParityCases()
    {
        // The frame fields whose value the simulation has to reproduce, each read by a sponsor that
        // approves payment only on the answer named here.
        yield return ParityCase("SponsorRequiresZeroExecutionGasUsed", 0x0A, approveWhenZero: true, expectedValid: false);
        yield return ParityCase("SponsorRequiresNonZeroExecutionGasUsed", 0x0A, approveWhenZero: false, expectedValid: true);
        // Frame status is recorded on both paths, so it agrees whatever the gas receipts do.
        yield return ParityCase("SponsorRequiresSuccessfulPredecessor", 0x05, approveWhenZero: false, expectedValid: true);
    }

    [TestCaseSource(nameof(PrefixVerdictParityCases))]
    public void SimulationAndExecution_SponsorReadsThePrecedingFrame_ReachTheSameVerdict(byte param, bool approveWhenZero, bool expectedValid)
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        DeployContract(Sponsor, ApprovesOnFrameReading(param, approveWhenZero, FrameFlags.ApprovePayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default));

        AssertPrefixVerdictParity(tx, expectedValid);
    }

    [Test]
    public void SimulationAndExecution_SenderReadsTheDeployFramesStateGas_ReachTheSameVerdict()
    {
        // The opening deploy frame is the one prefix frame that spends state gas, so it is the only
        // shape from which a following frame reads a non-zero gas_used.state.
        byte[] initCode = Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.SSTORE)
            .ForInitOf(ApprovesOnFrameReading(0x0B, approveWhenZero: false, FrameFlags.ApproveExecutionAndPayment)).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);

        AssertPrefixVerdictParity(DeployTx(initCode), expectedValid: true);
    }

    [Test]
    public void SimulationAndExecution_DeployFrameInitcodeSetsSelfDelegate_ReachTheSameVerdict()
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip7851Enabled = true });
        DeployContract(TestItem.AddressE, ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] initCode = Prepare.EvmCode.SETSELFDELEGATE(TestItem.AddressE).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);

        AssertPrefixVerdictParity(DeployTx(initCode), expectedValid: true);
    }

    [Test]
    public void Simulate_FrameThatTouchesTheBeneficiary_PaysTheColdAccessWhileExecutionStaysWarm()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        DeployContract(Beneficiary, ApproveCode(FrameFlags.ApprovePayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Beneficiary, gasLimit: 2_000, UInt256.Zero, default));

        (TransactionResult simulated, FrameTxValidationTracer tracer) = Simulate(tx);
        TransactionResult executed = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.False, tracer.ViolationReason);
            Assert.That(simulated.TransactionExecuted, Is.False, "the simulation does not warm the beneficiary, so 2000 gas does not cover the access");
            Assert.That(executed.TransactionExecuted, Is.True, executed.ErrorDescription);
        }
    }

    [Test]
    public void SimulationAndExecution_SenderTouchesAHelperBudgetedForAWarmCoinbase_RefusedWhateverTheBeneficiary(
        [Values(Instruction.STATICCALL, Instruction.EXTCODESIZE)] Instruction opcode,
        [Values] bool headBeneficiaryIsHelper, [Values] bool blockBeneficiaryIsHelper)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        Prepare access = opcode == Instruction.STATICCALL
            ? Prepare.EvmCode.StaticCall(TestItem.AddressC, 0)
            : Prepare.EvmCode.PushData(TestItem.AddressC).Op(Instruction.EXTCODESIZE);
        string reason = opcode == Instruction.STATICCALL
            ? $"STATICCALL in the VERIFY frame of tx.sender to {TestItem.AddressC}, which is not a precompile permitted in the pure context"
            : "EXTCODESIZE in the VERIFY frame of tx.sender";
        DeployContract(Sender, [.. access.Op(Instruction.POP).Done, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 2_000, UInt256.Zero, default));

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx, beneficiary: headBeneficiaryIsHelper ? TestItem.AddressC : Beneficiary);
        TransactionResult executed = Execute(tx, blockBeneficiaryIsHelper ? TestItem.AddressC : Beneficiary);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed.TransactionExecuted, Is.EqualTo(blockBeneficiaryIsHelper), executed.ErrorDescription);
            Assert.That(tracer.ViolationReason, Is.EqualTo(reason));
            Assert.That(tracer.Violated, Is.True);
        }
    }

    // The expiry verifier is a predeploy, not a precompile, so a leading expiry frame owes a cold account access
    // before its code runs. The pool's native shortcut prices the frame at exactly this floor.
    [TestCase(Eip8141Constants.ExpiryFrameExecutionGas - 1, false, TestName = "Parity_ExpiryFrameOneGasBelowItsCost_InvalidatesTheTransaction")]
    [TestCase(Eip8141Constants.ExpiryFrameExecutionGas, true, TestName = "Parity_ExpiryFrameAtItsExactCost_IsValid")]
    public void Execute_ExpiryFrameAtItsExactCost_IsTheBoundary(ulong expiryGasLimit, bool expectedValid)
    {
        FundAccount(Sender, 1.Ether);
        DeployContract(Eip8141Constants.ExpiryVerifierAddress, Eip8141Constants.ExpiryVerifierCode);
        byte[] deadline = new byte[Eip8141Constants.ExpiryDataLength];
        BinaryPrimitives.WriteUInt64BigEndian(deadline, ulong.MaxValue);

        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Secp256k1Proof(Sender),
            new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, expiryGasLimit, UInt256.Zero, deadline),
            FrameTxTestFrames.SelfVerify(Eip8038Constants.WarmAccess));
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);

        AssertPrefixVerdictParity(tx, expectedValid, expectedValid ? null : OutOfGasHalt);
    }

    // The prefix leaves no payer either way: one halts without approving, the other reverts.
    [TestCase(false, TestName = "Simulate_PrefixNeverSetsPayer_Rejected")]
    [TestCase(true, TestName = "Simulate_PrefixReverts_Rejected")]
    public void Simulate_PrefixResolvingNoPayer_Rejected(bool reverts)
    {
        byte[] prefix = reverts
            ? Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done
            : Prepare.EvmCode.Op(Instruction.STOP).Done;
        DeployContract(Sender, prefix, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_PrefixUsesRelaxedOpcode_ResolvesPayer(
        [Values(Instruction.ORIGIN, Instruction.BLOBHASH, Instruction.TLOAD)] Instruction opcode)
    {
        // Each reads the frame or transaction payload, not the block environment, so none makes the
        // prefix depend on state that could differ between simulation and inclusion.
        byte[] probe = Prepare.EvmCode.PushData(0).Op(opcode).Op(Instruction.POP).Done;
        DeployContract(Sender, [.. probe, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Violated, Is.False);
            Assert.That(tracer.Payer, Is.EqualTo(Sender));
        }
    }

    [Test]
    public void Simulate_PrefixRunsAnEip7979Subroutine_ResolvesPayerOnlyWhenEnabled([Values] bool eip7979)
    {
        // CALLSUB and RETURNSUB are pure control flow, so the prefix may use them once they are defined.
        UseSpec(new Bogota { IsEip8141Enabled = true, IsEip7979Enabled = eip7979 });
        byte[] approve = ApproveCode(FrameFlags.ApproveExecutionAndPayment);
        byte subroutine = (byte)(3 + approve.Length);
        byte[] code = [(byte)Instruction.PUSH1, subroutine, (byte)Instruction.CALLSUB, .. approve, (byte)Instruction.CALLDEST, (byte)Instruction.RETURNSUB];
        DeployContract(Sender, code, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(eip7979));
            Assert.That(tracer.Violated, Is.EqualTo(!eip7979));
            Assert.That(tracer.ViolationReason, Is.EqualTo(eip7979 ? null : BadInstructionHalt));
            Assert.That(tracer.Payer, Is.EqualTo(eip7979 ? Sender : null));
        }
    }

    [Test]
    public void Simulate_PrefixUsesAnUndefinedOpcode_RejectedByTheBadInstructionHalt()
    {
        // 0xF6 is undefined on every fork we ship, so the EVM's own halt fails the prefix and the tracer
        // needs no rule for it.
        byte[] code = [0xf6, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)];
        DeployContract(Sender, code, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_PrefixExceedsMaxVerifyGas_RejectedAsOverBudget()
    {
        // A capped frame that then runs out of gas must report as over-budget, not as a plain revert.
        byte[] code = Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done;
        DeployContract(Sender, code, 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 10_000_000, UInt256.Zero, default));

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("MAX_VERIFY_GAS"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [TestCase(Eip8141Constants.MaxVerifyGas, false, TestName = "Simulate_PrefixAboveTheSharedFloor_RejectedAsOverBudget")]
    [TestCase(500_000ul, true, TestName = "Simulate_PrefixAboveTheSharedFloor_ResolvesPayerUnderARaisedBudget")]
    public void Simulate_PrefixAboveTheSharedFloor_IsJudgedAgainstTheTracersBudget(ulong maxVerifyGas, bool resolves)
    {
        byte[] countdownFrom15400 = [0x61, 0x3c, 0x28, 0x5b, 0x60, 0x01, 0x90, 0x03, 0x80, 0x60, 0x03, 0x57, 0x50];
        DeployContract(Sender, [.. countdownFrom15400, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 450_000, UInt256.Zero, default));
        FrameTxValidationTracer tracer = new(tx.SenderAddress!, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec, maxVerifyGas: maxVerifyGas);

        TransactionResult result = Run(tx, tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(resolves));
            Assert.That(tracer.Violated, Is.EqualTo(!resolves));
            Assert.That(tracer.ViolationReason, Is.EqualTo(resolves ? null : OutOfGasHalt));
            Assert.That(tracer.Payer, Is.EqualTo(resolves ? Sender : null));
            Assert.That(result.ErrorDescription ?? string.Empty, resolves ? Is.Empty : Does.Contain("MAX_VERIFY_GAS"));
        }
    }

    [Test]
    public void Simulate_PrefixCallsCodelessTarget_RecordsViolation() =>
        AssertPrefixCallTarget(TestItem.AddressC, violates: true);

    [Test]
    public void Simulate_PaymasterCallsExistingContract_Allowed()
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        Transaction tx = SponsoredTx(Prepare.EvmCode.StaticCall(TestItem.AddressC, 50_000).Done);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.False);
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
        }
    }

    [TestCase(1, "value-carrying CALL in validation prefix", TestName = "Simulate_PrefixCallCodesAnExistingContractWithValue_RecordsViolation")]
    [TestCase(0, null, TestName = "Simulate_PrefixCallCodesAnExistingContractWithoutValue_ResolvesTheSender")]
    public void Simulate_PrefixCallCodesAnExistingContract_IsRefusedOnlyWhenItCarriesValue(int value, string? reason)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(SponsoredTx(Prepare.EvmCode.CallCode(TestItem.AddressC, 50_000, (UInt256)value).Done));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(reason));
            Assert.That(tracer.Payer, Is.EqualTo(reason is null ? Sponsor : null));
        }
    }

    [Test]
    // A precompile carries no code, so classifying targets on code alone would refuse the one class whose
    // behaviour no account state can move.
    public void Simulate_PrefixCallsPrecompile_Allowed() =>
        AssertPrefixCallTarget(IdentityPrecompile, violates: false);

    // The target is a contract, but its EIP-7702 authority can repoint the designation, and under EIP-7851 so can
    // an ECDSA-disabled one by SETSELFDELEGATE, so the code the prefix runs is third-party mutable.
    [TestCase(false, false, "disallowed target")]
    [TestCase(false, true, "disallowed target")]
    [TestCase(true, false, BadInstructionHalt)]
    [TestCase(true, true, "disallowed target")]
    public void Simulate_PrefixCallsDelegatedTarget_RecordsViolation(bool ecdsaDisabled, bool eip7851, string reason)
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip7851Enabled = eip7851 });
        DeployContract(TestItem.AddressE, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(TestItem.AddressC, ecdsaDisabled
            ? Eip7851Constants.CreateEcdsaDisabledDelegation(TestItem.AddressE)
            : [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressE.Bytes]);

        AssertPrefixCallTarget(TestItem.AddressC, violates: true, reason);
    }

    // EXTCODECOPY's operands are all zero, which reads as a forbidden target itself, so only its allowed
    // row tells a correct target slot from a wrong one; the refused row alone would pass on either.
    [TestCase(Instruction.EXTCODESIZE, 0, false, TestName = "EXTCODESIZE of a helper contract is allowed")]
    [TestCase(Instruction.EXTCODESIZE, 0, true, TestName = "EXTCODESIZE of a codeless target is refused")]
    [TestCase(Instruction.EXTCODEHASH, 0, true, TestName = "EXTCODEHASH of a codeless target is refused")]
    [TestCase(Instruction.EXTCODECOPY, 3, false, TestName = "EXTCODECOPY of a helper contract is allowed")]
    [TestCase(Instruction.EXTCODECOPY, 3, true, TestName = "EXTCODECOPY of a codeless target is refused")]
    public void Simulate_PaymasterReadsForeignCode_IsClassifiedByTheTarget(Instruction opcode, int extraOperands, bool violates)
    {
        if (!violates) DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);

        byte[] code = ZeroWords(extraOperands).PushData(TestItem.AddressC).Op(opcode).Done;

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(SponsoredTx(code));

        Assert.That(tracer.ViolationReason, violates ? Does.Contain("disallowed target") : Is.Null);
        if (!violates) Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
    }

    // Matched on the reason, so an unrelated rule firing first cannot stand in for the target one.
    private FrameTxValidationTracer AssertPrefixCallTarget(Address target, bool violates, string reason = "disallowed target", Instruction call = Instruction.STATICCALL)
    {
        Prepare prepare = call switch
        {
            Instruction.STATICCALL => Prepare.EvmCode.StaticCall(target, 50_000),
            Instruction.DELEGATECALL => Prepare.EvmCode.DelegateCall(target, 50_000),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
        };
        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(SponsoredTx(prepare.Done));

        Assert.That(tracer.ViolationReason, violates ? Does.Contain(reason) : Is.Null);
        return tracer;
    }

    private static Prepare ZeroWords(int count)
    {
        Prepare code = Prepare.EvmCode;
        for (int i = 0; i < count; i++) code = code.PushData(0);
        return code;
    }

    private static IEnumerable<TestCaseData> SenderVerifyFrameViolations()
    {
        static TestCaseData Case(string name, Prepare code, string reason) =>
            new TestCaseData(code.Done, reason).SetName($"Simulate_SenderVerifyFrame_{name}_RecordsViolationThoughValidInABlock");

        static string NotPure(Address target) => $"STATICCALL in the VERIFY frame of tx.sender to {target}, which is not a precompile permitted in the pure context";

        yield return Case("StaticCallsAContract", Prepare.EvmCode.StaticCall(TestItem.AddressC, 50_000), NotPure(TestItem.AddressC));
        yield return Case("StaticCallsTheSender", ZeroWords(4).Op(Instruction.ADDRESS).PushData(0).Op(Instruction.STATICCALL), NotPure(Sender));
        yield return Case("CallsAContract", Prepare.EvmCode.Call(TestItem.AddressC, 50_000), "CALL in the VERIFY frame of tx.sender");
        yield return Case("CallCodesAContract", Prepare.EvmCode.CallCode(TestItem.AddressC, 50_000), "CALLCODE in the VERIFY frame of tx.sender");
        yield return Case("DelegateCallsAContract", Prepare.EvmCode.DelegateCall(TestItem.AddressC, 50_000), "DELEGATECALL in the VERIFY frame of tx.sender");
        yield return Case("CallsAPrecompile", Prepare.EvmCode.Call(IdentityPrecompile, 50_000), "CALL in the VERIFY frame of tx.sender");
        yield return Case("CallCodesAPrecompile", Prepare.EvmCode.CallCode(IdentityPrecompile, 50_000), "CALLCODE in the VERIFY frame of tx.sender");
        yield return Case("DelegateCallsAPrecompile", Prepare.EvmCode.DelegateCall(IdentityPrecompile, 50_000), "DELEGATECALL in the VERIFY frame of tx.sender");
        yield return Case("ReadsAContractCodeSize", Prepare.EvmCode.PushData(TestItem.AddressC).Op(Instruction.EXTCODESIZE), "EXTCODESIZE in the VERIFY frame of tx.sender");
        yield return Case("ReadsAContractCodeHash", Prepare.EvmCode.PushData(TestItem.AddressC).Op(Instruction.EXTCODEHASH), "EXTCODEHASH in the VERIFY frame of tx.sender");
        yield return Case("CopiesAContractCode", ZeroWords(3).PushData(TestItem.AddressC).Op(Instruction.EXTCODECOPY), "EXTCODECOPY in the VERIFY frame of tx.sender");
        yield return Case("ReadsTheSenderCodeSize", Prepare.EvmCode.Op(Instruction.ADDRESS).Op(Instruction.EXTCODESIZE), "EXTCODESIZE in the VERIFY frame of tx.sender");
    }

    [Test]
    public void Simulate_SenderVerifyFrameApprovingExecutionOnly_RecordsViolationThoughValidInABlock()
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        Transaction tx = SponsoredTx(
            [],
            Prepare.EvmCode.StaticCall(TestItem.AddressC, 50_000).Op(Instruction.POP).Done);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);
        TransactionResult executed = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo($"STATICCALL in the VERIFY frame of tx.sender to {TestItem.AddressC}, which is not a precompile permitted in the pure context"));
            Assert.That(tracer.Payer, Is.Null);
            Assert.That(executed.TransactionExecuted, Is.True, executed.ErrorDescription);
        }
    }

    [TestCaseSource(nameof(SenderVerifyFrameViolations))]
    public void Simulate_SenderVerifyFrameBreakingAnOpcodeRule_RecordsViolationThoughValidInABlock(byte[] prologue, string reason)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Sender, [.. prologue, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);
        TransactionResult executed = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(reason));
            Assert.That(tracer.Violated, Is.True);
            Assert.That(executed.TransactionExecuted, Is.True, executed.ErrorDescription);
        }
    }

    [TestCase(0x0A, "FRAMEPARAM_EXECUTION_GAS_USED in the VERIFY frame of tx.sender")]
    [TestCase(0x0B, null)]
    public void Simulate_SenderVerifyFrameReadingAnEarlierFrame_IsRefusedOnlyForTheExecutionGasUsed(byte param, string? reason)
    {
        DeployContract(Eip8141Constants.ExpiryVerifierAddress, Eip8141Constants.ExpiryVerifierCode);
        byte[] prologue = Prepare.EvmCode.PushData(param).PushData(0).Op(Instruction.FRAMEPARAM).Op(Instruction.POP).Done;
        DeployContract(Sender, [.. prologue, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);
        Transaction tx = FrameTx(nonce: 0, ExpiryVerifyFrame(), SelfVerifyFrame());

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);
        TransactionResult executed = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(reason));
            Assert.That(tracer.Violated, Is.EqualTo(reason is not null));
            if (reason is null) Assert.That(tracer.Payer, Is.EqualTo(Sender));
            Assert.That(executed.TransactionExecuted, Is.True, executed.ErrorDescription);
        }
    }

    [Test]
    public void Simulate_SenderVerifyFrameStaticCallsAPrecompile_ResolvesTheSender([Values] bool withGas)
    {
        Prepare call = withGas
            ? Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(IdentityPrecompile).Op(Instruction.GAS).Op(Instruction.STATICCALL)
            : Prepare.EvmCode.StaticCall(IdentityPrecompile, 50_000);
        DeployContract(Sender, [.. call.Op(Instruction.POP).Done, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(FrameTx(nonce: 0, SelfVerifyFrame()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(Sender));
        }
    }

    [Test]
    public void Simulate_SenderVerifyFrameStaticCallsEcRecover_IsBannedOnlyUnderEip8151([Values] bool eip8151)
    {
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = eip8151 });
        DeployContract(Sender, [.. EcRecoverCode(Eip8151Tests.CreateInput(OwnerKey)), .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(FrameTx(nonce: 0, SelfVerifyFrame()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, eip8151
                ? Is.EqualTo($"STATICCALL in the VERIFY frame of tx.sender to {PrecompiledAddresses.ECRecover}, which is not a precompile permitted in the pure context")
                : Is.Null);
            Assert.That(tracer.Payer, eip8151 ? Is.Null : Is.EqualTo(Sender));
        }
    }

    [Test]
    public void Simulate_SenderDelegatedToAWallet_IsRefusedOnlyWhenTheWalletCallsAContract([Values] bool callsAContract)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        byte[] prologue = callsAContract ? Prepare.EvmCode.StaticCall(TestItem.AddressC, 50_000).Op(Instruction.POP).Done : [];
        DeployContract(TestItem.AddressF, [.. prologue, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)]);
        DeployContract(Sender, [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressF.Bytes], 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(FrameTx(nonce: 0, SelfVerifyFrame()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, callsAContract
                ? Is.EqualTo($"STATICCALL in the VERIFY frame of tx.sender to {TestItem.AddressC}, which is not a precompile permitted in the pure context")
                : Is.Null);
            Assert.That(tracer.Payer, callsAContract ? Is.Null : Is.EqualTo(Sender));
        }
    }

    // The banned list is the security surface of admission, so it is swept whole: any of these in the
    // validation prefix rejects the transaction even though the frame goes on to call APPROVE.
    private static IEnumerable<TestCaseData> BannedOpcodes()
    {
        foreach (Instruction op in new[]
                 {
                     Instruction.GASPRICE, Instruction.BLOCKHASH, Instruction.COINBASE,
                     Instruction.TIMESTAMP, Instruction.NUMBER, Instruction.PREVRANDAO, Instruction.GASLIMIT,
                     Instruction.BASEFEE, Instruction.BLOBBASEFEE, Instruction.SLOTNUM, Instruction.SELFBALANCE,
                     Instruction.INVALID,
                 })
        {
            yield return new TestCaseData((byte)op, 0).SetName($"banned {op}");
        }

        foreach (Instruction op in new[] { Instruction.BALANCE, Instruction.SELFDESTRUCT })
        {
            yield return new TestCaseData((byte)op, 1).SetName($"banned {op}");
        }

        yield return new TestCaseData((byte)Instruction.SSTORE, 2).SetName("banned SSTORE");

        yield return new TestCaseData((byte)Instruction.CREATE, 3).SetName("banned CREATE");
        yield return new TestCaseData((byte)Instruction.CREATE2, 4).SetName("banned CREATE2");
    }

    [TestCaseSource(nameof(BannedOpcodes))]
    public void Simulate_PrefixUsesBannedOpcode_RecordsViolation(byte banned, int operands)
    {
        Prepare code = Prepare.EvmCode;
        for (int i = 0; i < operands; i++) code = code.PushData(0);
        byte[] deployed = code.Op((Instruction)banned)
            .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
        DeployContract(Sender, deployed, 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(FrameTx(nonce: 0, SelfVerifyFrame()));

        Assert.That(tracer.Violated, Is.True);
    }

    [Test]
    public void InstructionMask_LeavesOutOnlyOpcodesTheTracerIgnores()
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance)
        {
            IsEip8141Enabled = true,
            IsEip5920Enabled = true,
            IsEip8298Enabled = true,
            IsEip8360Enabled = true,
            IsEip7851Enabled = true,
        });
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(
            new CodeInfo(new byte[] { (byte)Instruction.STOP }),
            executingAccount: Sender,
            caller: Sender,
            codeSource: Sender,
            callDepth: 0,
            value: UInt256.Zero,
            inputData: ReadOnlyMemory<byte>.Empty);
        byte[] words = new byte[5 * 32];
        words.AsSpan().Fill(0xff);
        IInstructionTracingFilter filter = new FrameTxValidationTracer(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);
        UInt256 mask = filter.InstructionMask;

        List<Instruction> reacted = [];
        for (int op = 0; op <= byte.MaxValue; op++)
        {
            if (!(mask & (UInt256.One << op)).IsZero) continue;

            FrameTxValidationTracer tracer = new(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);
            tracer.StartOperation(0, (Instruction)op, 0, env);
            tracer.SetOperationStack(new TraceStack(words));
            if (tracer.Violated) reacted.Add((Instruction)op);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reacted, Is.Empty);
            Assert.That((mask & (UInt256.One << (int)Instruction.SLOAD)).IsZero, Is.False);
        }
    }

    [Test]
    public void Simulate_PrefixUsesPay_BannedWhenEnabledAndHaltsOtherwise([Values] bool enabled)
    {
        UseSpec(new Bogota { IsEip8141Enabled = true, IsEip5920Enabled = enabled });
        byte[] deployed = Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.PAY)
            .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
        DeployContract(Sender, deployed, 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(FrameTx(nonce: 0, SelfVerifyFrame()));

        Assert.That(tracer.ViolationReason, Is.EqualTo(enabled ? "banned opcode PAY in validation prefix" : BadInstructionHalt));
    }

#if EIP8298_SETCODEFROM // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
    // Banned in every prefix frame, deploy-frame initcode at tx.sender included. With EIP-8298 off, SETCODEFROM is
    // undefined, so the prefix must fare exactly as with another undefined opcode (0xF6).
    [Test]
    public void Simulate_PrefixUsesSetCodeFrom_BannedOnlyUnderEip8298([Values] bool eip8298, [Values] bool inDeployFrame)
    {
        UseBogotaWithFrames(eip8298);
        DeployContract(TestItem.AddressC, ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAdoptingPrefix((byte)Instruction.SETCODEFROM, inDeployFrame);

        if (eip8298)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.ViolationReason, Is.EqualTo("banned opcode SETCODEFROM in validation prefix"));
                Assert.That(tracer.Payer, Is.Null);
            }
            return;
        }

        (TransactionResult undefinedResult, FrameTxValidationTracer undefinedTracer) = SimulateAdoptingPrefix(0xf6, inDeployFrame);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(undefinedTracer.ViolationReason));
            Assert.That(tracer.Payer, Is.EqualTo(undefinedTracer.Payer));
            Assert.That(result.TransactionExecuted, Is.EqualTo(undefinedResult.TransactionExecuted));
            Assert.That(result.ErrorDescription, Is.EqualTo(undefinedResult.ErrorDescription));
        }
    }

#endif
    // With its EIP off, the opcode is undefined, so the prefix must fare exactly as with another undefined opcode (0x0C).
    [TestCase(Instruction.TCREATE, true)]
    [TestCase(Instruction.TCREATE, false)]
    [TestCase(Instruction.SETSELFDELEGATE, true)]
    [TestCase(Instruction.SETSELFDELEGATE, false)]
    public void Simulate_PrefixUsesGatedOpcode_BannedOnlyWhenItsEipIsEnabled(Instruction opcode, bool enabled)
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance)
        {
            IsEip8141Enabled = true,
            IsEip8360Enabled = enabled && opcode == Instruction.TCREATE,
            IsEip7851Enabled = enabled && opcode == Instruction.SETSELFDELEGATE,
        });

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateOpcodeBeforeApprove((byte)opcode);

        if (enabled)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.ViolationReason, Is.EqualTo($"banned opcode {opcode} in validation prefix"));
                Assert.That(tracer.Payer, Is.Null);
            }
            return;
        }

        (TransactionResult undefinedResult, FrameTxValidationTracer undefinedTracer) = SimulateOpcodeBeforeApprove(0x0c);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(undefinedTracer.ViolationReason));
            Assert.That(tracer.Payer, Is.EqualTo(undefinedTracer.Payer));
            Assert.That(result.TransactionExecuted, Is.EqualTo(undefinedResult.TransactionExecuted));
            Assert.That(result.ErrorDescription, Is.EqualTo(undefinedResult.ErrorDescription));
        }
    }

    /// <summary>Runs <paramref name="opcode"/> on four zero operands in a self-verify frame that then approves.</summary>
    private (TransactionResult, FrameTxValidationTracer) SimulateOpcodeBeforeApprove(byte opcode)
    {
        byte[] operands = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).Done;
        DeployContract(Sender, [.. operands, opcode, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);
        return SimulateAllowingAbort(FrameTx(nonce: 0, SelfVerifyFrame()));
    }

    /// <summary>Runs <paramref name="opcode"/> on <see cref="TestItem.AddressC"/> in deploy-frame initcode or a self-verify frame.</summary>
    private (TransactionResult, FrameTxValidationTracer) SimulateAdoptingPrefix(byte opcode, bool inDeployFrame)
    {
        byte[] adopt = [.. Prepare.EvmCode.PushData(TestItem.AddressC).Done, opcode, (byte)Instruction.POP];
        if (!inDeployFrame)
        {
            DeployContract(Sender, [.. adopt, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);
            return SimulateAllowingAbort(FrameTx(nonce: 0, SelfVerifyFrame()));
        }

        // A distinct initcode per opcode keeps each run's deployed sender fresh.
        byte[] initCode = [.. adopt, (byte)Instruction.STOP];
        FundAccount(InstallFactory(initCode), 1.Ether);
        return SimulateAllowingAbort(DeployTx(initCode));
    }

    private void UseBogotaWithFrames(bool eip8298) =>
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip8298Enabled = eip8298 });

#if EIP8298_SETCODEFROM // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
    // Under EIP-8298 a helper holding SETCODEFROM as an instruction is refused, and one that can only reach it by
    // delegating (DELEGATECALL, CALLCODE) is admitted but recorded as a code dependency. The same bytes as PUSH
    // data or EIP-8024 immediates cannot run. With it off, as on master.
    public sealed record MutableCodeTarget(string Name, byte[] Code, bool Refused, bool Tracked)
    {
        public override string ToString() => Name;
    }

    private static readonly MutableCodeTarget[] MutableCodeTargets =
    [
        new("plain code", [(byte)Instruction.STOP], false, false),
        new("SETCODEFROM", [(byte)Instruction.SETCODEFROM, (byte)Instruction.STOP], true, false),
        new("DELEGATECALL", [(byte)Instruction.DELEGATECALL, (byte)Instruction.STOP], false, true),
        new("CALLCODE", [(byte)Instruction.CALLCODE, (byte)Instruction.STOP], false, true),
        new("DELEGATECALL and SETCODEFROM", [(byte)Instruction.DELEGATECALL, (byte)Instruction.SETCODEFROM, (byte)Instruction.STOP], true, false),
        new("PUSH data", [(byte)Instruction.PUSH2, (byte)Instruction.SETCODEFROM, (byte)Instruction.DELEGATECALL, (byte)Instruction.STOP], false, false),
        new("EIP-8024 immediates", [(byte)Instruction.DUPN, (byte)Instruction.SETCODEFROM, (byte)Instruction.EXCHANGE, (byte)Instruction.DELEGATECALL, (byte)Instruction.STOP], false, false),
    ];

    [Test]
    public void Simulate_PrefixCallsTargetWithMutableCode_IsClassifiedByItsCode(
        [ValueSource(nameof(MutableCodeTargets))] MutableCodeTarget target,
        [Values] bool eip8298,
        [Values(Instruction.STATICCALL, Instruction.DELEGATECALL)] Instruction call)
    {
        UseBogotaWithFrames(eip8298);
        DeployContract(TestItem.AddressC, target.Code);

        FrameTxValidationTracer tracer = AssertPrefixCallTarget(TestItem.AddressC, target.Refused && eip8298, "has mutable code", call);

        Assert.That(tracer.CodeDependencies, target.Tracked && eip8298
            ? Is.EqualTo(new[] { new FrameTxCodeDependency(TestItem.AddressC, ValueKeccak.Compute(target.Code)) })
            : Is.Empty);
    }

#endif
    // A proxy account delegating into an implementation that holds DELEGATECALL is admitted, with the
    // implementation recorded so the pool revalidates and caps on its code.
    [Test]
    public void Simulate_ProxyAccountDelegatingIntoADelegatingImplementation_Admitted()
    {
        UseBogotaWithFrames(eip8298: true);
        byte[] implementation = Prepare.EvmCode.PushData(1).Op(Instruction.POP).STOP().Op(Instruction.DELEGATECALL).Done;
        DeployContract(TestItem.AddressC, implementation);
        Transaction tx = SponsoredTx(Prepare.EvmCode.DelegateCall(TestItem.AddressC, 50_000).Op(Instruction.POP).Done);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
            Assert.That(tracer.CodeDependencies, Is.EqualTo(new[]
            {
                new FrameTxCodeDependency(Sponsor, _stateProvider.GetCodeHash(Sponsor)),
                new FrameTxCodeDependency(TestItem.AddressC, ValueKeccak.Compute(implementation)),
            }));
        }
    }

    [Test]
    public void Simulate_DelegatedPaymasterTarget_ResolvesAndClassifiesDelegateCode(
        [Values] bool eip8298,
        [Values(Instruction.STOP, Instruction.DELEGATECALL, Instruction.CALLCODE)] Instruction held)
    {
        UseBogotaWithFrames(eip8298);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        // Delegate address intentionally carries 0xf4 (DELEGATECALL) so scanning the 23-byte designation would misclassify it.
        Address delegateAddress = new("0x000000000000000000000000000000000000f401");
        byte[] delegateCode = held == Instruction.STOP
            ? ApproveCode(FrameFlags.ApprovePayment)
            : [.. ApproveCode(FrameFlags.ApprovePayment), (byte)Instruction.STOP, (byte)held];
        DeployContract(delegateAddress, delegateCode);
        DeployContract(Sponsor, [.. Eip7702Constants.DelegationHeader, .. delegateAddress.Bytes], 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default));

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
            Assert.That(tracer.CodeDependencies,
                Is.EqualTo(new[] { new FrameTxCodeDependency(delegateAddress, ValueKeccak.Compute(delegateCode)) }));
        }
    }

#if EIP8298_SETCODEFROM // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
    [Test]
    public void Simulate_DelegatedPaymasterTargetWithSetCodeFromDelegate_IsRefusedUnderEip8298([Values] bool eip8298)
    {
        UseBogotaWithFrames(eip8298);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        byte[] delegateCode = [.. ApproveCode(FrameFlags.ApprovePayment), (byte)Instruction.STOP, (byte)Instruction.SETCODEFROM];
        DeployContract(TestItem.AddressC, delegateCode);
        DeployContract(Sponsor, [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes], 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default));

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, eip8298 ? Does.Contain("has mutable code") : Is.Null);
            if (!eip8298) Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, eip8298 ? Is.Null : Is.EqualTo(Sponsor));
            Assert.That(tracer.CodeDependencies, eip8298
                ? Is.Empty
                : Is.EqualTo(new[] { new FrameTxCodeDependency(TestItem.AddressC, ValueKeccak.Compute(delegateCode)) }));
        }
    }

#endif
    public enum ForbiddenPaymasterDelegate
    {
        Codeless,
        DefaultAccount,
        ChainedDelegation,
        SelfDelegation,
        Precompile,
    }

    [Test]
    public void Simulate_DelegatedPaymasterTargetWithForbiddenDelegate_RecordsViolation([Values] ForbiddenPaymasterDelegate kind)
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        Address delegateAddress;
        switch (kind)
        {
            case ForbiddenPaymasterDelegate.Codeless:
                delegateAddress = TestItem.AddressC;
                break;
            case ForbiddenPaymasterDelegate.DefaultAccount:
                delegateAddress = Eip8141Constants.DefaultAccountAddress;
                break;
            case ForbiddenPaymasterDelegate.ChainedDelegation:
                DeployContract(TestItem.AddressE, ApproveCode(FrameFlags.ApprovePayment));
                DeployContract(TestItem.AddressC, [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressE.Bytes]);
                delegateAddress = TestItem.AddressC;
                break;
            case ForbiddenPaymasterDelegate.SelfDelegation:
                delegateAddress = Sponsor;
                break;
            case ForbiddenPaymasterDelegate.Precompile:
                delegateAddress = IdentityPrecompile;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }

        DeployContract(Sponsor, [.. Eip7702Constants.DelegationHeader, .. delegateAddress.Bytes], 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default));

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        Assert.That(tracer.ViolationReason, Does.Contain("not an undelegated contract"));
    }

    [Test]
    public void Simulate_DelegatedPaymasterDelegate_EnforcesValidationTraceRules()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        byte[] delegateCode = [.. Prepare.EvmCode.Op(Instruction.TIMESTAMP).Op(Instruction.POP).Done, .. ApproveCode(FrameFlags.ApprovePayment)];
        DeployContract(TestItem.AddressC, delegateCode);
        DeployContract(Sponsor, [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes], 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default));

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        Assert.That(tracer.ViolationReason, Does.Contain("TIMESTAMP"));
    }

    [Test]
    public void Simulate_NonPaymasterPrefixTargetWithEip7702Delegation_RecordsViolation()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        DeployContract(TestItem.AddressE, [(byte)Instruction.STOP]);
        DeployContract(TestItem.AddressC, [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressE.Bytes]);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.None, TestItem.AddressC, gasLimit: 200_000, UInt256.Zero, default),
            SelfVerifyFrame());

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        Assert.That(tracer.ViolationReason, Does.Contain("delegated"));
    }

    [Test]
    public void Simulate_PaymasterTargetWithMutableCode_IsClassifiedByItsCode(
        [Values] bool eip8298,
        [Values(Instruction.DELEGATECALL, Instruction.CALLCODE)] Instruction held)
    {
        UseBogotaWithFrames(eip8298);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        byte[] sponsorCode = [.. ApproveCode(FrameFlags.ApprovePayment), (byte)Instruction.STOP, (byte)held];
        DeployContract(Sponsor, sponsorCode, 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default));

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
            Assert.That(tracer.CodeDependencies, eip8298
                ? Is.EqualTo(new[] { new FrameTxCodeDependency(Sponsor, ValueKeccak.Compute(sponsorCode)) })
                : Is.Empty);
        }
    }

#if EIP8298_SETCODEFROM // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
    [Test]
    public void Simulate_PaymasterTargetWithSetCodeFrom_IsRefusedUnderEip8298([Values] bool eip8298)
    {
        UseBogotaWithFrames(eip8298);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        DeployContract(Sponsor, [.. ApproveCode(FrameFlags.ApprovePayment), (byte)Instruction.STOP, (byte)Instruction.SETCODEFROM], 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default));

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, eip8298 ? Does.Contain("has mutable code") : Is.Null);
            if (!eip8298) Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, eip8298 ? Is.Null : Is.EqualTo(Sponsor));
            Assert.That(tracer.CodeDependencies, Is.Empty);
        }
    }

#endif
    [Test]
    public void Simulate_CodelessEoaSponsor_Allowed()
    {
        UseBogotaWithFrames(eip8298: true);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        FundAccount(Sponsor, 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Secp256k1Proof(Sender),
            FrameTxTestFrames.Secp256k1Proof(Sponsor),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default));
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyD, proofIndex: 1);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
            Assert.That(tracer.CodeDependencies, Is.Empty);
        }
    }

    private static readonly PrivateKey WalletKey = TestItem.PrivateKeyC;
    private static readonly Address Authenticator = TestItem.AddressF;
    private static readonly Address Callee = TestItem.AddressB;

    private void UseKeystoreSpec() =>
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip8298Enabled = true, IsEip7851Enabled = true });

    private void SetUpKeyedAccount(Address account, byte[]? keystoreCode = null, bool deployKeystore = true)
    {
        if (deployKeystore) Eip8141KeystoreContracts.Deploy(_stateProvider, Spec, keystoreCode);
        DeployContract(account, Eip7851Constants.CreateEcdsaDisabledDelegation(Eip8141Constants.DefaultAccountAddress.Bytes), 1.Ether);
        Eip8141KeystoreContracts.AddRow(_stateProvider, Spec, account, Eip8141KeystoreContracts.KeyId(WalletKey.Address));
    }

    private static Transaction KeyedSenderTx(byte[]? auth = null, params TxFrame[] frames)
    {
        Transaction tx = FrameTx(nonce: 0, [FrameTxTestFrames.Secp256k1Proof(WalletKey.Address),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, auth ?? Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address)), .. frames]);
        FrameTxTestFrames.SignSecp256k1(tx, WalletKey);
        return tx;
    }

    [Test]
    public void Simulate_KeyedSenderCallingTheCanonicalKeystore_IsAcceptedAndReachesTheSameVerdictAsExecution()
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);

        AssertPrefixVerdictParity(KeyedSenderTx(), expectedValid: true);
    }

    [Test]
    public void Simulate_KeyedSenderCallingTheCanonicalKeystore_RecordsTheAuthenticatorAndClaimReader()
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(KeyedSenderTx());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(Sender));
            Assert.That(tracer.MadeKeystoreCall, Is.True);
            Assert.That(tracer.SenderDelegate, Is.Null);
            Assert.That(tracer.CodeDependencies, Is.EquivalentTo(new[]
            {
                new FrameTxCodeDependency(Eip8141KeystoreContracts.AuthenticatorAddress, ValueKeccak.Compute(Eip8141KeystoreContracts.Secp256k1AuthenticatorCode), CountsTowardAccountLimit: false),
                new FrameTxCodeDependency(Eip8141KeystoreContracts.ClaimReaderAddress, ValueKeccak.Compute(Eip8141KeystoreContracts.ClaimReaderCode), CountsTowardAccountLimit: false),
            }));
        }
    }

    [Test]
    public void Simulate_KeystoreCallees_CountTowardTheTransactionLimit()
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(KeyedSenderTx(), maxCodeDependencies: 1);

        Assert.That(tracer.ViolationReason, Is.EqualTo("validation prefix relies on the code of more than 1 accounts"));
    }

    [Test]
    public void ReportAction_KeystoreCalleeWithDelegateCall_CountsTowardTheAccountLimit()
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);
        byte[] code = [(byte)Instruction.STOP, (byte)Instruction.DELEGATECALL];
        DeployContract(Authenticator, code);
        FrameTxValidationTracer tracer = new(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);

        ReportKeystoreCallee(tracer, Authenticator);

        Assert.That(tracer.CodeDependencies, Is.EqualTo(new[] { new FrameTxCodeDependency(Authenticator, ValueKeccak.Compute(code)) }));
    }

    [Test]
    public void ReportAction_KeystoreCalleeThatIsAlsoAPaymasterDelegate_CountsOnceTowardTheAccountLimit([Values] bool paymasterFirst)
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);
        Address callee = Eip8141KeystoreContracts.AuthenticatorAddress;
        DeployContract(Sponsor, [.. Eip7702Constants.DelegationHeader, .. callee.Bytes]);
        FrameTxValidationTracer tracer = new(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec, maxCodeDependencies: 1);
        TxFrame pay = FrameTxTestFrames.Pay(Sponsor, gasLimit: 40_000);

        if (paymasterFirst) ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(pay, isDeployFrame: false, Sponsor);
        ReportKeystoreCallee(tracer, callee);
        if (!paymasterFirst) ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(pay, isDeployFrame: false, Sponsor);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(tracer.CodeDependencies, Is.EqualTo(new[] { new FrameTxCodeDependency(callee, _stateProvider.GetCodeHash(callee)) }));
        }
    }

    private static void ReportKeystoreCallee(FrameTxValidationTracer tracer, Address callee)
    {
        ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(FrameTxTestFrames.OnlyVerify(), isDeployFrame: false, Sender);
        tracer.ReportAction(100_000, UInt256.Zero, Sender, Eip8141Constants.KeystoreAddress, default, ExecutionType.STATICCALL);
        tracer.ReportAction(50_000, UInt256.Zero, Eip8141Constants.KeystoreAddress, callee, default, ExecutionType.STATICCALL);
    }

    [Test]
    public void Simulate_KeystoreCodeHashPlaceholder_IsTheHashOfTheTestKeystore() =>
        Assert.That(ValueKeccak.Compute(Eip8141KeystoreContracts.KeystoreCode), Is.EqualTo(Eip8141Constants.KeystoreCodeHash));

    public enum KeystoreRefusal
    {
        NonCanonicalCode,
        NoCode,
    }

    [Test]
    public void Simulate_KeyedSenderCallingAKeystoreThatIsNotCanonical_IsRejected([Values] KeystoreRefusal refusal)
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender, refusal == KeystoreRefusal.NonCanonicalCode ? [.. Eip8141KeystoreContracts.KeystoreCode, (byte)Instruction.STOP] : [], deployKeystore: true);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(KeyedSenderTx());

        Assert.That(tracer.ViolationReason, Is.EqualTo("KEYSTORE does not hold the canonical code"));
    }

    [Test]
    public void Simulate_KeyedSponsor_IsRejectedForReadingARowThatIsNotTheSenders()
    {
        UseKeystoreSpec();
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        SetUpKeyedAccount(Sponsor);
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Secp256k1Proof(WalletKey.Address),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address)));
        FrameTxTestFrames.SignSecp256k1(tx, WalletKey);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        Assert.That(tracer.ViolationReason, Is.EqualTo("SLOAD outside tx.sender storage"));
    }

    public enum AuthenticatorBehavior
    {
        CallsAContract,
        RevertingCallee,
        CallsTheKeystore,
        CallsAnEmptyAccount,
        CallsADelegatedAccount,
        UsesCall,
        UsesDelegatecall,
        UsesCallcode,
        UsesExtcodesize,
        UsesExtcodecopy,
        UsesExtcodehash,
        ReadsItsOwnStorage,
        GasBeforeStaticcall,
        GasNotBeforeAStaticcall,
        HandlesAnExceptionalHaltOfACallee,
    }

    private static byte[] AuthenticatorCode(AuthenticatorBehavior behavior)
    {
        static Prepare call(Instruction type, Address target) => type is Instruction.CALL or Instruction.CALLCODE
            ? Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(0).PushData(target).PushData(50_000).Op(type)
            : Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(target).PushData(50_000).Op(type);
        Prepare body = behavior switch
        {
            AuthenticatorBehavior.CallsAContract or AuthenticatorBehavior.RevertingCallee or AuthenticatorBehavior.HandlesAnExceptionalHaltOfACallee => call(Instruction.STATICCALL, Callee),
            AuthenticatorBehavior.CallsTheKeystore => call(Instruction.STATICCALL, Eip8141Constants.KeystoreAddress),
            AuthenticatorBehavior.CallsAnEmptyAccount => call(Instruction.STATICCALL, TestItem.AddressC),
            AuthenticatorBehavior.CallsADelegatedAccount => call(Instruction.STATICCALL, TestItem.AddressC),
            AuthenticatorBehavior.UsesCall => call(Instruction.CALL, Callee),
            AuthenticatorBehavior.UsesCallcode => call(Instruction.CALLCODE, Callee),
            AuthenticatorBehavior.UsesDelegatecall => call(Instruction.DELEGATECALL, Callee),
            AuthenticatorBehavior.UsesExtcodesize => Prepare.EvmCode.PushData(Callee).Op(Instruction.EXTCODESIZE),
            AuthenticatorBehavior.UsesExtcodecopy => Prepare.EvmCode.PushData(1).PushData(0).PushData(0).PushData(Callee).Op(Instruction.EXTCODECOPY).PushData(0),
            AuthenticatorBehavior.UsesExtcodehash => Prepare.EvmCode.PushData(Callee).Op(Instruction.EXTCODEHASH),
            AuthenticatorBehavior.ReadsItsOwnStorage => Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD),
            AuthenticatorBehavior.GasBeforeStaticcall => Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(Callee).Op(Instruction.GAS).Op(Instruction.STATICCALL),
            _ => Prepare.EvmCode.Op(Instruction.GAS),
        };
        return [.. body.Op(Instruction.POP).Done, .. Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.MSTORE).PushData(32).PushData(0).Op(Instruction.RETURN).Done];
    }

    private static byte[] CalleeCode(AuthenticatorBehavior behavior) => behavior switch
    {
        AuthenticatorBehavior.RevertingCallee => Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done,
        AuthenticatorBehavior.HandlesAnExceptionalHaltOfACallee => [(byte)Instruction.ADD],
        _ => Prepare.EvmCode.Op(Instruction.STOP).Done,
    };

    private static string? ExpectedViolation(AuthenticatorBehavior behavior) => behavior switch
    {
        AuthenticatorBehavior.CallsTheKeystore => "disallowed target",
        AuthenticatorBehavior.CallsAnEmptyAccount or AuthenticatorBehavior.CallsADelegatedAccount => "disallowed target",
        AuthenticatorBehavior.UsesCall => "CALL in the call to the Keystore",
        AuthenticatorBehavior.UsesCallcode => "CALLCODE in the call to the Keystore",
        AuthenticatorBehavior.UsesDelegatecall => "DELEGATECALL in the call to the Keystore",
        AuthenticatorBehavior.UsesExtcodesize => "EXTCODESIZE in the call to the Keystore",
        AuthenticatorBehavior.UsesExtcodecopy => "EXTCODECOPY in the call to the Keystore",
        AuthenticatorBehavior.UsesExtcodehash => "EXTCODEHASH in the call to the Keystore",
        AuthenticatorBehavior.ReadsItsOwnStorage => $"SLOAD by {Authenticator} in the call to the Keystore",
        AuthenticatorBehavior.GasNotBeforeAStaticcall => "GAS not immediately followed by a STATICCALL in the call to the Keystore",
        AuthenticatorBehavior.HandlesAnExceptionalHaltOfACallee => "halted exceptionally",
        _ => null,
    };

    [Test]
    public void Simulate_CodeInTheKeystoreCall_FollowsTheRulesOfThePublicPool([Values] AuthenticatorBehavior behavior)
    {
        UseKeystoreSpec();
        Eip8141KeystoreContracts.Deploy(_stateProvider, Spec);
        DeployContract(Authenticator, AuthenticatorCode(behavior));
        DeployContract(Callee, CalleeCode(behavior));
        if (behavior == AuthenticatorBehavior.CallsADelegatedAccount) DeployContract(TestItem.AddressC, [.. Eip7702Constants.DelegationHeader, .. Callee.Bytes]);
        DeployContract(Sender, Eip7851Constants.CreateEcdsaDisabledDelegation(Eip8141Constants.DefaultAccountAddress.Bytes), 1.Ether);
        Eip8141KeystoreContracts.AddRow(_stateProvider, Spec, Sender, [.. new byte[31], 1], authenticator: Authenticator);
        Transaction tx = FrameTx(nonce: 0, new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, Authenticator.Bytes.ToArray()));

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        string? expected = ExpectedViolation(behavior);
        if (expected is null) Assert.That(tracer.ViolationReason, Is.Null);
        else Assert.That(tracer.ViolationReason, Does.Contain(expected));
    }

    [Test]
    public void LoadOperationStorage_InTheKeystoreCall_ReadsOneKeystoreSlotAndNothingElse([Values] bool inTheCall, [Values(1, 2)] int distinctSlots, [Values] bool otherAccount)
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);
        FrameTxValidationTracer tracer = new(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);
        TxFrame verify = new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, default);
        ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(verify, isDeployFrame: false, Sender);
        if (inTheCall) tracer.ReportAction(100_000, UInt256.Zero, Sender, Eip8141Constants.KeystoreAddress, default, ExecutionType.STATICCALL);

        for (int i = 0; i < distinctSlots; i++) tracer.LoadOperationStorage(Eip8141Constants.KeystoreAddress, (UInt256)i, default);
        tracer.LoadOperationStorage(Eip8141Constants.KeystoreAddress, UInt256.Zero, default);
        if (otherAccount) tracer.LoadOperationStorage(Authenticator, UInt256.Zero, default);

        Assert.That(tracer.Violated, Is.EqualTo(!inTheCall || distinctSlots > 1 || otherAccount), tracer.ViolationReason);
    }

    [Test]
    public void ReportAction_KeystoreCallThatTheDefaultCodeDoesNotMake_OpensNoKeystoreCall([Values] bool fromSender, [Values] bool inSenderVerifyFrame)
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);
        FrameTxValidationTracer tracer = new(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);
        TxFrame frame = new(inSenderVerifyFrame ? FrameMode.Verify : FrameMode.Default, FrameFlags.None, target: null, gasLimit: 200_000, UInt256.Zero, default);
        ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(frame, isDeployFrame: false, Sender);

        tracer.ReportAction(100_000, UInt256.Zero, fromSender ? Sender : TestItem.AddressC, Eip8141Constants.KeystoreAddress, default, ExecutionType.STATICCALL);
        tracer.LoadOperationStorage(Eip8141Constants.KeystoreAddress, UInt256.Zero, default);

        Assert.That(tracer.Violated, Is.EqualTo(!(fromSender && inSenderVerifyFrame)));
    }

    [Test]
    public void Simulate_FrameCallInTheKeystoreCall_IsRejectedWhenItHaltsExceptionallyEvenIfHandled()
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);
        FrameTxValidationTracer tracer = new(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);
        TxFrame verify = new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, default);
        ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(verify, isDeployFrame: false, Sender);
        tracer.ReportAction(100_000, UInt256.Zero, Sender, Eip8141Constants.KeystoreAddress, default, ExecutionType.STATICCALL);
        tracer.ReportActionRevert(100, default);
        Assert.That(tracer.Violated, Is.False, "a revert is not a halt");

        tracer.ReportActionError(EvmExceptionType.OutOfGas);

        Assert.That(tracer.Violated, Is.True);
    }

    private static readonly Address WalletCode = new("0x000000000000000000000000000000000000c0de");
    private static readonly Address Halter = new("0x000000000000000000000000000000000000ba17");
    private static readonly Address Bn254Add = Address.FromNumber(6);

    private void UseWalletSpec() =>
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip8298Enabled = true, IsEip7851Enabled = true, IsEip8151Enabled = true });

    private void SetUpWallet(byte[] walletCode, bool delegated = false, byte[]? keystoreCode = null)
    {
        Eip8141KeystoreContracts.Deploy(_stateProvider, Spec, keystoreCode);
        Eip8141KeystoreContracts.AddRow(_stateProvider, Spec, Sender, Eip8141KeystoreContracts.KeyId(WalletKey.Address));
        if (!delegated)
        {
            DeployContract(Sender, walletCode, 1.Ether);
            return;
        }

        DeployContract(WalletCode, walletCode);
        DeployContract(Sender, [.. Eip7702Constants.DelegationHeader, .. WalletCode.Bytes], 1.Ether);
    }

    private static Prepare WithKeystoreCall(Prepare code, byte[] input, Instruction callType = Instruction.STATICCALL, bool forwardAllGas = false, int value = 0, int gas = 1_000_000) =>
        KeystoreCallOverMemory(code.StoreDataInMemory(0, input), input.Length, callType, forwardAllGas, value, gas);

    private static Prepare KeystoreCallOverMemory(Prepare code, int inputLength, Instruction callType, bool forwardAllGas = false, int value = 0, int gas = 1_000_000)
    {
        code = code.PushData(64).PushData(0).PushData(inputLength).PushData(0);
        if (callType == Instruction.CALL) code = code.PushData(value);
        code = code.PushData(Eip8141Constants.KeystoreAddress);
        return (forwardAllGas ? code.Op(Instruction.GAS) : code.PushData(gas)).Op(callType);
    }

    private static byte[] ThenApprove(Prepare code) =>
        [.. code.Done, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)];

    private static byte[] AuthenticateTransactionOf(Address authenticator) =>
        Eip8141DefaultCode.EncodeAuthenticateTransaction(Sender, authenticator.Bytes);

    private static Prepare HaltingCall(Prepare code, bool precompile) => precompile
        ? code.StoreDataInMemory(0, [.. new byte[31], 1, .. new byte[31], 1]).PushData(0).PushData(0).PushData(128).PushData(0).PushData(Bn254Add).PushData(10_000).Op(Instruction.STATICCALL)
        : code.StaticCall(Halter, 10_000);

    private static byte[] ReturningOne(Prepare code) =>
        [.. code.Done, .. Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.MSTORE).PushData(32).PushData(0).Op(Instruction.RETURN).Done];

    private static byte[] AuthenticatorCalling(params Address[] callees)
    {
        Prepare code = Prepare.EvmCode;
        foreach (Address callee in callees) code = code.StaticCall(callee, 50_000).Op(Instruction.POP);
        return ReturningOne(code);
    }

    private static Address CalleeAt(int index) => Address.FromNumber((UInt256)(0x10_000 + index));

    private void SetUpKeyedAuthenticator()
    {
        Eip8141KeystoreContracts.Deploy(_stateProvider, Spec);
        DeployContract(Sender, Eip7851Constants.CreateEcdsaDisabledDelegation(Eip8141Constants.DefaultAccountAddress.Bytes), 1.Ether);
        Eip8141KeystoreContracts.AddRow(_stateProvider, Spec, Sender, [.. new byte[31], 1], authenticator: Authenticator);
    }

    private (TransactionResult, FrameTxValidationTracer) SimulateAuthenticator() =>
        SimulateAllowingAbort(KeyedSenderTx(Authenticator.Bytes.ToArray()));

    private static string WalletCallViolation => $"STATICCALL in the VERIFY frame of tx.sender to {Eip8141Constants.KeystoreAddress}, which is not a precompile permitted in the pure context";

    private (TransactionResult, FrameTxValidationTracer) SimulateWallet() => SimulateAllowingAbort(KeyedSenderTx());

    [Test]
    public void Simulate_WalletCallingTheKeystore_IsRejectedEvenWhenTheKeySignedTheTransaction([Values] bool delegated)
    {
        UseWalletSpec();
        byte[] input = Eip8141DefaultCode.EncodeAuthenticateTransaction(Sender, Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address));
        Prepare approvesOnKnownKey = WithKeystoreCall(Prepare.EvmCode, input).PushData(0).Op(Instruction.MLOAD).Op(Instruction.ISZERO).Op(Instruction.ISZERO).Op(Instruction.AND)
            .PushData((byte)FrameFlags.ApproveExecutionAndPayment).Op(Instruction.MUL).PushData(0).PushData(0).Op(Instruction.APPROVE);
        SetUpWallet(approvesOnKnownKey.Done, delegated);

        Transaction tx = KeyedSenderTx();
        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(WalletCallViolation));
            Assert.That(tracer.MadeKeystoreCall, Is.False);
            Assert.That(Execute(tx).TransactionExecuted, Is.True);
        }
    }

    [TestCase(0x1b78af85u, TestName = "authenticate")]
    [TestCase(0xf3971b05u, TestName = "authenticateTransaction")]
    [TestCase(0x3e8df244u, TestName = "signer")]
    [TestCase(0x46f6dce2u, TestName = "signerCount")]
    public void Simulate_WalletKeystoreCall_IsRejectedForEachViewOfTheKeystore(uint selector)
    {
        UseWalletSpec();
        byte[] input = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(input, selector);
        Sender.Bytes.CopyTo(input.AsSpan(16));
        SetUpWallet(ThenApprove(WithKeystoreCall(Prepare.EvmCode, input).Op(Instruction.POP)));

        (_, FrameTxValidationTracer tracer) = SimulateWallet();

        Assert.That(tracer.ViolationReason, Is.EqualTo(WalletCallViolation));
    }

    public enum KeystoreCallInput
    {
        UnknownSelector,
        ThirtyFiveBytes,
        OtherAccount,
        DirtyUpperBytes,
    }

    [Test]
    public void Simulate_WalletKeystoreCallWhoseInputIsNotAViewCallAboutTheSender_IsRejected([Values] KeystoreCallInput kind)
    {
        UseWalletSpec();
        byte[] input = Eip8141DefaultCode.EncodeSignerCount(kind == KeystoreCallInput.OtherAccount ? TestItem.AddressC : Sender);
        if (kind == KeystoreCallInput.UnknownSelector) input[3] ^= 1;
        if (kind == KeystoreCallInput.DirtyUpperBytes) input[4] = 1;
        if (kind == KeystoreCallInput.ThirtyFiveBytes) input = input[..35];
        SetUpWallet(ThenApprove(WithKeystoreCall(Prepare.EvmCode, input).Op(Instruction.POP)));

        (_, FrameTxValidationTracer tracer) = SimulateWallet();

        Assert.That(tracer.ViolationReason, Is.EqualTo(WalletCallViolation));
    }

    [Test]
    public void Simulate_WalletCallingAKeystoreThatIsNotCanonical_IsRejected()
    {
        UseWalletSpec();
        SetUpWallet(ThenApprove(WithKeystoreCall(Prepare.EvmCode, Eip8141DefaultCode.EncodeSignerCount(Sender)).Op(Instruction.POP)),
            keystoreCode: [.. Eip8141KeystoreContracts.KeystoreCode, (byte)Instruction.STOP]);

        (_, FrameTxValidationTracer tracer) = SimulateWallet();

        Assert.That(tracer.ViolationReason, Is.EqualTo(WalletCallViolation));
    }

    [TestCase(Instruction.STATICCALL, true, TestName = "a STATICCALL from code that the wallet calls")]
    [TestCase(Instruction.CALL, false, TestName = "a CALL from the wallet")]
    public void Simulate_CallToTheKeystoreThatIsNotAKeystoreCall_IsRejected(Instruction callType, bool fromCalledCode)
    {
        UseWalletSpec();
        byte[] input = Eip8141DefaultCode.EncodeSignerCount(Sender);
        if (fromCalledCode) DeployContract(Callee, WithKeystoreCall(Prepare.EvmCode, input, callType).Done);
        SetUpWallet(ThenApprove((fromCalledCode ? Prepare.EvmCode.StaticCall(Callee, 100_000) : WithKeystoreCall(Prepare.EvmCode, input, callType)).Op(Instruction.POP)));

        (_, FrameTxValidationTracer tracer) = SimulateWallet();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(fromCalledCode
                ? $"STATICCALL in the VERIFY frame of tx.sender to {Callee}, which is not a precompile permitted in the pure context"
                : "CALL in the VERIFY frame of tx.sender"));
            Assert.That(tracer.MadeKeystoreCall, Is.False);
        }
    }

    [TestCase(new[] { 7 }, false)]
    [TestCase(new[] { 8 }, false)]
    [TestCase(new[] { 3, 3 }, false)]
    [TestCase(new[] { 3, 4 }, false)]
    [TestCase(new[] { 7, 7 }, true)]
    public void Simulate_KeystoreCallsOfAFrame_RecordEachDistinctCalleeOnce(int[] calleesPerAuthenticator, bool sameAccountsTwice)
    {
        UseWalletSpec();
        Prepare initcode = Prepare.EvmCode;
        int next = 0;
        for (int i = 0; i < calleesPerAuthenticator.Length; i++)
        {
            int first = sameAccountsTwice ? 0 : next;
            Address[] callees = Enumerable.Range(first, calleesPerAuthenticator[i]).Select(CalleeAt).ToArray();
            next = first + callees.Length + 1;
            Address authenticator = CalleeAt(first + callees.Length);
            if (i == 0 || !sameAccountsTwice)
            {
                foreach (Address callee in callees) DeployContract(callee, Prepare.EvmCode.Op(Instruction.STOP).Done);
                DeployContract(authenticator, AuthenticatorCalling([.. callees, .. callees]));
            }

            initcode = CallAboutItself(initcode, Eip8141DefaultCode.EncodeAuthenticateTransaction(Address.Zero, authenticator.Bytes));
        }

        (_, FrameTxValidationTracer tracer, _) = SimulateInitCodeCallingTheKeystore(initcode.Done);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(tracer.CodeDependencies, Has.Count.EqualTo(next));
        }
    }

    public enum AuthenticatorTarget
    {
        Keystore,
        Sender,
        Codeless,
        Eip7702Delegation,
        Eip7851Delegation,
        EcRecover,
        PermittedPrecompile,
        RevertingContract,
    }

    [Test]
    public void Simulate_AuthenticatorCallingATarget_IsAdmittedOnlyForAPermittedPrecompileOrAContract([Values] AuthenticatorTarget kind)
    {
        UseWalletSpec();
        Address target = kind switch
        {
            AuthenticatorTarget.Keystore => Eip8141Constants.KeystoreAddress,
            AuthenticatorTarget.Sender => Sender,
            AuthenticatorTarget.EcRecover => PrecompiledAddresses.ECRecover,
            AuthenticatorTarget.PermittedPrecompile => IdentityPrecompile,
            _ => Callee,
        };
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        if (kind == AuthenticatorTarget.Eip7702Delegation) DeployContract(Callee, [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes]);
        if (kind == AuthenticatorTarget.Eip7851Delegation) DeployContract(Callee, Eip7851Constants.CreateEcdsaDisabledDelegation(TestItem.AddressC.Bytes));
        if (kind == AuthenticatorTarget.RevertingContract) DeployContract(Callee, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        DeployContract(Authenticator, AuthenticatorCalling(target));
        SetUpKeyedAuthenticator();

        (_, FrameTxValidationTracer tracer) = SimulateAuthenticator();

        if (kind is AuthenticatorTarget.PermittedPrecompile or AuthenticatorTarget.RevertingContract) Assert.That(tracer.ViolationReason, Is.Null);
        else Assert.That(tracer.ViolationReason, Does.Contain("STATICCALL in the call to the Keystore to disallowed target"));
    }

    private static IEnumerable<TestCaseData> AuthenticatorOpcodeCases()
    {
        yield return new TestCaseData(Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).Op(Instruction.POP), $"SLOAD by {Authenticator} in the call to the Keystore").SetName("SLOAD");
        yield return new TestCaseData(Prepare.EvmCode.PushData(0).Op(Instruction.TLOAD).Op(Instruction.POP), null).SetName("TLOAD");
        yield return new TestCaseData(Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(Callee).Op(Instruction.GAS).Op(Instruction.STATICCALL).Op(Instruction.POP), null)
            .SetName("GAS before a STATICCALL");
        yield return new TestCaseData(Prepare.EvmCode.Op(Instruction.GAS).Op(Instruction.POP), "GAS not immediately followed by a STATICCALL in the call to the Keystore").SetName("GAS before anything else");
        yield return new TestCaseData(Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(0).PushData(Callee).Op(Instruction.GAS).Op(Instruction.CALL).Op(Instruction.POP),
            "GAS not immediately followed by a STATICCALL in the call to the Keystore").SetName("GAS before a CALL");
        yield return new TestCaseData(Prepare.EvmCode.PushData(0x0A).PushData(0).Op(Instruction.FRAMEPARAM).Op(Instruction.POP), "FRAMEPARAM_EXECUTION_GAS_USED in the call to the Keystore")
            .SetName("FRAMEPARAM_EXECUTION_GAS_USED");
    }

    [TestCaseSource(nameof(AuthenticatorOpcodeCases))]
    public void Simulate_OpcodeOfTheAuthenticatorInADefaultCodeKeystoreCall_FollowsTheRulesOfTheCall(Prepare body, string? violation)
    {
        UseWalletSpec();
        DeployContract(Callee, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Authenticator, ReturningOne(body));
        SetUpKeyedAuthenticator();

        (_, FrameTxValidationTracer tracer) = SimulateAuthenticator();

        Assert.That(tracer.ViolationReason, Is.EqualTo(violation));
    }

    public enum HaltPosition
    {
        BeforeTheKeystoreCall,
        InTheKeystoreCall,
        AfterTheKeystoreCall,
        WithoutAKeystoreCall,
    }

    [Test]
    public void Simulate_HaltInTheWalletVerifyFrame_IsRejectedEvenIfHandled([Values] HaltPosition position, [Values] bool precompile)
    {
        UseWalletSpec();
        DeployContract(Halter, [(byte)Instruction.ADD]);
        DeployContract(Authenticator, position == HaltPosition.InTheKeystoreCall ? ReturningOne(HaltingCall(Prepare.EvmCode, precompile).Op(Instruction.POP)) : AuthenticatorCalling());
        Prepare wallet = Prepare.EvmCode;
        if (position is HaltPosition.BeforeTheKeystoreCall or HaltPosition.WithoutAKeystoreCall) wallet = HaltingCall(wallet, precompile).Op(Instruction.POP);
        if (position != HaltPosition.WithoutAKeystoreCall) wallet = WithKeystoreCall(wallet, AuthenticateTransactionOf(Authenticator)).Op(Instruction.POP);
        if (position == HaltPosition.AfterTheKeystoreCall) wallet = HaltingCall(wallet, precompile).Op(Instruction.POP);
        SetUpWallet(ThenApprove(wallet));

        (_, FrameTxValidationTracer tracer) = SimulateWallet();

        using (Assert.EnterMultipleScope())
        {
            if (position is HaltPosition.InTheKeystoreCall or HaltPosition.AfterTheKeystoreCall)
            {
                Assert.That(tracer.ViolationReason, Is.EqualTo(WalletCallViolation));
            }
            else if (!precompile)
            {
                Assert.That(tracer.ViolationReason, Is.EqualTo($"STATICCALL in the VERIFY frame of tx.sender to {Halter}, which is not a precompile permitted in the pure context"));
            }
            else
            {
                Assert.That(tracer.ViolationReason, Is.EqualTo(OutOfGasHalt));
                Assert.That(tracer.Payer, Is.Null);
            }
        }
    }

    [Test]
    public void Simulate_PayerVerifyFrameHandlesFailedContractCall_AdmitsOnlyRevert([Values] bool reverts)
    {
        DeployContract(Callee, reverts ? Prepare.EvmCode.Revert(0, 0).Done : [(byte)Instruction.ADD]);
        Transaction tx = SponsoredTx(Prepare.EvmCode.StaticCall(Callee, 10_000).Op(Instruction.POP).Done);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.EqualTo(!reverts));
            Assert.That(tracer.ViolationReason, reverts ? Is.Null : Is.EqualTo(StackUnderflowHalt));
            Assert.That(tracer.Payer, reverts ? Is.EqualTo(Sponsor) : Is.Null);
        }
    }

    [Test]
    public void Simulate_WalletReadingItsOwnStorageAfterTheKeystoreCall_IsRejected()
    {
        UseWalletSpec();
        SetUpWallet(ThenApprove(WithKeystoreCall(Prepare.EvmCode, Eip8141DefaultCode.EncodeSignerCount(Sender)).Op(Instruction.POP).PushData(0).Op(Instruction.SLOAD).Op(Instruction.POP)));

        (_, FrameTxValidationTracer tracer) = SimulateWallet();

        Assert.That(tracer.ViolationReason, Is.EqualTo(WalletCallViolation));
    }

    [Test]
    public void Simulate_CalleeInTheKeystoreCallThatCannotPayForTheAccess_HaltsWithoutBeingRead()
    {
        UseWalletSpec();
        DeployContract(Callee, Prepare.EvmCode.StaticCall(TestItem.AddressC, 0).Done);
        DeployContract(Authenticator, ReturningOne(Prepare.EvmCode.StaticCall(Callee, 2_000).Op(Instruction.POP)));
        SetUpKeyedAuthenticator();

        (_, FrameTxValidationTracer tracer) = SimulateAuthenticator();

        Assert.That(tracer.ViolationReason, Is.EqualTo(OutOfGasHalt));
    }

    [Test]
    public void Simulate_StaticCallToTheKeystoreThatCannotPayForTheAccess_DoesNotReadTheKeystore()
    {
        UseWalletSpec();
        SetUpWallet(ThenApprove(WithKeystoreCall(Prepare.EvmCode, Eip8141DefaultCode.EncodeSignerCount(Sender)).Op(Instruction.POP)), keystoreCode: []);
        Transaction tx = FrameTx(nonce: 0, new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 1_000, UInt256.Zero, default));

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(WalletCallViolation));
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(tracer.MadeKeystoreCall, Is.False);
        }
    }

    [Test]
    public void Simulate_ViolationReportedWithTheActionOfACallee_StopsBeforeTheCalleeRunsCode()
    {
        UseWalletSpec();
        DeployContract(TestItem.AddressC, Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).Op(Instruction.STOP).Done);
        DeployContract(Callee, [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes]);
        DeployContract(Authenticator, AuthenticatorCalling(Callee));
        SetUpKeyedAuthenticator();
        Transaction tx = KeyedSenderTx(Authenticator.Bytes.ToArray());
        CodeRunRecorder recorder = new(Tracer(tx));

        Assert.Throws<OperationCanceledException>(() => RunWith(tx, recorder));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorder.Inner.ViolationReason, Is.EqualTo($"STATICCALL in the call to the Keystore to disallowed target {Callee}"));
            Assert.That(recorder.CodeRunBy, Does.Contain(Authenticator));
            Assert.That(recorder.CodeRunBy, Does.Not.Contain(Callee));
        }
    }

    [Test]
    public void Simulate_DefaultCodeKeystoreCall_CostsTheSameGasWhenAnAccountItCallsIsTheBeneficiary([Values] bool authenticatorIsBeneficiary)
    {
        UseWalletSpec();
        DeployContract(Callee, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Authenticator, AuthenticatorCalling(Callee));
        SetUpKeyedAuthenticator();

        ulong leastGas = LeastAdmittedVerifyGas(Beneficiary);
        ulong leastGasWithTheBeneficiaryCalled = LeastAdmittedVerifyGas(authenticatorIsBeneficiary ? Authenticator : Callee);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(leastGas, Is.LessThan(200_000));
            Assert.That(leastGasWithTheBeneficiaryCalled, Is.EqualTo(leastGas));
        }
    }

    private ulong LeastAdmittedVerifyGas(Address beneficiary) =>
        LeastAdmittedVerifyGas(beneficiary, gas =>
        {
            Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Secp256k1Proof(WalletKey.Address),
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: gas, UInt256.Zero, Authenticator.Bytes.ToArray()));
            FrameTxTestFrames.SignSecp256k1(tx, WalletKey);
            return tx;
        });

    private ulong LeastAdmittedVerifyGas(Address beneficiary, Func<ulong, Transaction> txWithGas) =>
        LeastSufficientGas(gas =>
        {
            Transaction tx = txWithGas(gas);
            FrameTxValidationTracer tracer = Tracer(tx);
            try
            {
                RunWith(tx, tracer, beneficiary);
            }
            catch (OperationCanceledException)
            {
            }

            return !tracer.Violated && tracer.Payer == tx.SenderAddress;
        });

    private ulong LeastExecutedGas(Address beneficiary, Func<ulong, Transaction> txWithGas) =>
        LeastSufficientGas(gas => ExecuteWith(txWithGas(gas), beneficiary).TransactionExecuted);

    private static ulong LeastSufficientGas(Func<ulong, bool> suffices)
    {
        ulong low = 0;
        ulong high = 200_000;
        while (high - low > 1)
        {
            ulong mid = (low + high) / 2;
            if (suffices(mid)) high = mid;
            else low = mid;
        }

        return high;
    }

    private TransactionResult ExecuteWith(Transaction tx, Address beneficiary) =>
        RunWith(tx, NullTxTracer.Instance, beneficiary, ExecutionOptions.Restore);

    private TransactionResult RunWith(Transaction tx, ITxTracer tracer, Address? beneficiary = null, ExecutionOptions options = ExecutionOptions.FrameValidationPrefixOnly)
    {
        Block block = Build.A.Block.WithNumber(1).WithBaseFeePerGas(0).WithBeneficiary(beneficiary ?? Beneficiary).WithTransactions(tx).WithGasLimit(30_000_000).TestObject;
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
        return _transactionProcessor.Process(tx, tracer, options);
    }

    /// <summary>Forwards to a <see cref="FrameTxValidationTracer"/> and records every account whose code reached an opcode.</summary>
    private sealed class CodeRunRecorder(FrameTxValidationTracer inner) : TxTracer, ITxTracer, IFrameTxPrefixTracer, IFrameTxReceiptTracer, IInstructionTracingFilter
    {
        public FrameTxValidationTracer Inner => inner;
        public HashSet<Address> CodeRunBy { get; } = [];
        public override bool IsTracingInstructions => true;
        public override bool IsTracingOpLevelStorage => true;
        public override bool IsTracingStack => true;
        public override bool IsTracingReceipt => true;
        public override bool IsTracingActions => true;
        bool ITxTracer.IsCancelable => true;
        bool ITxTracer.IsCancelled => ((ITxTracer)inner).IsCancelled;
        public UInt256 InstructionMask => UInt256.MaxValue;
        public ulong MaxVerifyGas => inner.MaxVerifyGas;

        public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env)
        {
            CodeRunBy.Add(env.ExecutingAccount);
            inner.StartOperation(pc, opcode, gas, env);
        }

        public override void SetOperationStack(TraceStack stack) => inner.SetOperationStack(stack);
        public override void LoadOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> value) => inner.LoadOperationStorage(address, storageIndex, value);
        public override void SetOperationStorage(Address address, UInt256 storageIndex, ReadOnlySpan<byte> newValue, ReadOnlySpan<byte> currentValue) =>
            inner.SetOperationStorage(address, storageIndex, newValue, currentValue);
        public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType, bool isPrecompileCall = false) =>
            inner.ReportAction(gas, value, from, to, input, callType, isPrecompileCall);
        public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) => inner.ReportActionEnd(gas, output);
        public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode) => inner.ReportActionEnd(gas, deploymentAddress, deployedCode);
        public override void ReportActionError(EvmExceptionType evmExceptionType) => inner.ReportActionError(evmExceptionType);
        public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output) => inner.ReportActionRevert(gas, output);
        public override void ReportPrecompileAccountRead(Address address) => inner.ReportPrecompileAccountRead(address);
        void IFrameTxPrefixTracer.StartPrefixFrame(TxFrame frame, bool isDeployFrame, Address target) => ((IFrameTxPrefixTracer)inner).StartPrefixFrame(frame, isDeployFrame, target);
        void IFrameTxReceiptTracer.ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts) => ((IFrameTxReceiptTracer)inner).ReportFrameTxReceipt(payer, frameReceipts);
    }

    [Test]
    public void ReportActionRevert_InAFrameThatMakesAKeystoreCall_IsAHaltOnlyForAPrecompile([Values] bool precompile)
    {
        UseKeystoreSpec();
        SetUpKeyedAccount(Sender);
        FrameTxValidationTracer tracer = new(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);
        TxFrame verify = new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, default);
        ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(verify, isDeployFrame: false, Sender);
        tracer.ReportAction(100_000, UInt256.Zero, Sender, Eip8141Constants.KeystoreAddress, default, ExecutionType.STATICCALL);
        tracer.ReportActionEnd(100, default);

        tracer.ReportAction(100_000, UInt256.Zero, Sender, precompile ? IdentityPrecompile : Callee, default, ExecutionType.STATICCALL, isPrecompileCall: precompile);
        tracer.ReportActionRevert(100, default);

        Assert.That(tracer.Violated, Is.EqualTo(precompile), tracer.ViolationReason);
    }

    [Test]
    public void Simulate_MutableCodeVerdict_IsCachedPerCodeHashOnlyUnderEip8298([Values] bool eip8298)
    {
        UseBogotaWithFrames(eip8298);
        // Unique per run, so neither another test nor an earlier run has cached this code's verdict.
        byte[] targetCode = Prepare.EvmCode.PushData(Guid.NewGuid().ToByteArray()).Op(Instruction.STOP).Done;
        DeployContract(TestItem.AddressC, targetCode);
        (ValueHash256, bool) key = (ValueKeccak.Compute(targetCode), Spec.IsEip8024Enabled);

        AssertPrefixCallTarget(TestItem.AddressC, violates: false, "has mutable code");
        bool scanned = FrameTxValidationTracer.MutableCodeCache.TryGet(key, out FrameTxValidationTracer.CodeMutability cached);
        Assert.That(scanned, Is.EqualTo(eip8298), "verdict cached");
        if (!eip8298) return;
        Assert.That(cached, Is.EqualTo(FrameTxValidationTracer.CodeMutability.None), "cached verdict");

        // A seeded verdict is used as is, so the code is not scanned again.
        FrameTxValidationTracer.MutableCodeCache.Set(key, FrameTxValidationTracer.CodeMutability.Direct);
        AssertPrefixCallTarget(TestItem.AddressC, violates: true, "has mutable code");
    }

    // EIP-8151: ecRecover returns the signer only while its code is empty or a delegation, so an owner check in the
    // prefix depends on a third party's code. Under EIP-8298, which lets that code change, a returned signer is recorded
    // like a delegating helper, the same in a paymaster's pay frame. A withheld signer is not: its regular
    // code can only be replaced by other regular code, so it stays withheld.
    // With EIP-8151 off recovery reads no account, and with EIP-8298 and EIP-7851 off no code change can flip the result.
    public sealed record EcRecoverSigner(string Name, byte[] Code, bool Approves)
    {
        public override string ToString() => Name;
    }

    private static readonly EcRecoverSigner[] EcRecoverSigners =
    [
        new("codeless signer", [], true),
        new("delegated signer", [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressF.Bytes], true),
        new("signer with code", [(byte)Instruction.STOP], false),
    ];

    [Test]
    public void Simulate_PrefixRecoveringAnOwner_RecordsTheSignerAsACodeDependencyUnderEip8151AndEip8298(
        [ValueSource(nameof(EcRecoverSigners))] EcRecoverSigner signer,
        [Values] bool eip8151,
        [Values] bool eip8298,
        [Values] bool eip7851,
        [Values] bool inPayFrame)
    {
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = eip8151, IsEip8298Enabled = eip8298, IsEip7851Enabled = eip7851 });
        if (signer.Code.Length > 0) DeployContract(OwnerKey.Address, signer.Code);
        Address checker = inPayFrame ? Sponsor : Sender;
        if (inPayFrame) DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        DeployContract(checker, OwnerCheckCode(OwnerKey, inPayFrame ? FrameFlags.ApprovePayment : FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = inPayFrame
            ? FrameTx(nonce: 0,
                new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
                new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default))
            : FrameTx(nonce: 0, SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);
        bool refused = eip8151 && !inPayFrame;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, refused
                ? Is.EqualTo($"STATICCALL in the VERIFY frame of tx.sender to {PrecompiledAddresses.ECRecover}, which is not a precompile permitted in the pure context")
                : Is.Null);
            if (!refused) Assert.That(result.TransactionExecuted, Is.EqualTo(signer.Approves || !eip8151), result.ErrorDescription);
            Assert.That(tracer.Payer, !refused && (signer.Approves || !eip8151) ? Is.EqualTo(checker) : Is.Null);
            Assert.That(tracer.CodeDependencies, !refused && eip8151 && (eip8298 || eip7851) && signer.Approves
                ? Is.EqualTo(new[] { new FrameTxCodeDependency(OwnerKey.Address, ValueKeccak.Compute(signer.Code)) })
                : Is.Empty);
        }
    }

    public enum EcRecoverCall
    {
        Unrecoverable,
        RecoversTheSender,
        AfterThePrefix,
        VouchInputOfAThirdParty,
    }

    // A failed recovery reads no account, the sender's code is tracked already, and the frames after the payer is set
    // are never simulated, so none of these is a dependency.
    [TestCase(EcRecoverCall.Unrecoverable)]
    [TestCase(EcRecoverCall.RecoversTheSender)]
    [TestCase(EcRecoverCall.AfterThePrefix)]
    [TestCase(EcRecoverCall.VouchInputOfAThirdParty)]
    public void Simulate_EcRecoverOfNoThirdPartySignerInThePrefix_RecordsNoDependency(EcRecoverCall call)
    {
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = true, IsEip8565Enabled = true });
        Transaction tx;
        switch (call)
        {
            case EcRecoverCall.Unrecoverable:
                tx = SponsoredTx(EcRecoverCode(Eip8151Tests.CreateUnrecoverableInput()));
                break;
            case EcRecoverCall.RecoversTheSender:
                Assert.That(TestItem.PrivateKeyA.Address, Is.EqualTo(Sender));
                tx = SponsoredTx(EcRecoverCode(Eip8151Tests.CreateInput(TestItem.PrivateKeyA)));
                break;
            case EcRecoverCall.VouchInputOfAThirdParty:
                byte[] vouchInput = new byte[Eip8151Constants.InputLength];
                vouchInput[63] = 27;
                TestItem.AddressC.Bytes.CopyTo(vouchInput.AsSpan(vouchInput.Length - Address.Size));
                tx = SponsoredTx(EcRecoverCode(vouchInput));
                break;
            case EcRecoverCall.AfterThePrefix:
                DeployContract(TestItem.AddressC, [.. EcRecoverCode(Eip8151Tests.CreateInput(OwnerKey)), (byte)Instruction.STOP]);
                tx = SponsoredTx([],
                    new TxFrame(FrameMode.Sender, FrameFlags.None, TestItem.AddressC, gasLimit: 200_000, UInt256.Zero, default));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(call), call, null);
        }

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
            Assert.That(tracer.CodeDependencies, Is.Empty);
        }
    }

    [Test]
    public void Simulate_EcRecoverInANestedHelper_RecordsTheSignerNotTheHelper()
    {
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = true });
        // The helper holds no DELEGATECALL or CALLCODE, so it is no EIP-8298 dependency of its own.
        DeployContract(TestItem.AddressC, [.. EcRecoverCode(Eip8151Tests.CreateInput(OwnerKey)), (byte)Instruction.STOP]);
        Transaction tx = SponsoredTx(Prepare.EvmCode.StaticCall(TestItem.AddressC, 100_000).Op(Instruction.POP).Done);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(Sponsor));
            Assert.That(tracer.CodeDependencies, Is.EqualTo(new[] { new FrameTxCodeDependency(OwnerKey.Address, ValueKeccak.OfAnEmptyString) }));
        }
    }

    [Test]
    public void Simulate_EcRecoverOutOfGasInTheSignerCodeCheck_IsRejectedWithoutRecordingTheSigner()
    {
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = true });
        // EIP-8151: 3000 gas pays for recovery but not the cold access to the recovered account.
        byte[] call = Prepare.EvmCode.DynamicCallWithInput(Instruction.STATICCALL, PrecompiledAddresses.ECRecover, 3_000, Eip8151Tests.CreateInput(OwnerKey)).Op(Instruction.POP).Done;
        Transaction tx = SponsoredTx(call);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);
        TransactionResult executed = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(OutOfGasHalt));
            Assert.That(tracer.Payer, Is.Null);
            Assert.That(executed.TransactionExecuted, Is.True, executed.ErrorDescription);
            Assert.That(tracer.CodeDependencies, Is.Empty);
        }
    }

    [Test]
    public void Simulate_DelegateCallToEcRecover_RecordsTheRecoveredAccount()
    {
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = true });
        byte[] call = Prepare.EvmCode.DynamicCallWithInput(Instruction.DELEGATECALL, PrecompiledAddresses.ECRecover, 50_000, Eip8151Tests.CreateInput(OwnerKey)).Op(Instruction.POP).Done;

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(SponsoredTx(call));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.CodeDependencies, Is.EqualTo(new[]
            {
                new FrameTxCodeDependency(Sponsor, _stateProvider.GetCodeHash(Sponsor)),
                new FrameTxCodeDependency(OwnerKey.Address, ValueKeccak.OfAnEmptyString),
            }));
        }
    }

    // One dependency per signer ecRecover returned, however often the prefix recovers it; a withheld signer is none.
    [Test]
    public void Simulate_PrefixRecoveringSeveralSigners_RecordsEachReturnedSignerOnce()
    {
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = true });
        PrivateKey second = TestItem.PrivateKeys[10];
        PrivateKey withheld = TestItem.PrivateKeys[11];
        DeployContract(withheld.Address, [(byte)Instruction.STOP]);
        Transaction tx = SponsoredTx(
        [
            .. EcRecoverCode(Eip8151Tests.CreateInput(OwnerKey)),
            .. EcRecoverCode(Eip8151Tests.CreateInput(second)),
            .. EcRecoverCode(Eip8151Tests.CreateInput(OwnerKey)),
            .. EcRecoverCode(Eip8151Tests.CreateInput(withheld)),
        ]);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.CodeDependencies, Is.EqualTo(new[]
            {
                new FrameTxCodeDependency(OwnerKey.Address, ValueKeccak.OfAnEmptyString),
                new FrameTxCodeDependency(second.Address, ValueKeccak.OfAnEmptyString),
            }));
        }
    }

    // Signers and delegating helpers count against the same limit, and the first account over it violates the prefix.
    [Test]
    public void Simulate_PrefixRelyingOnMoreAccountsThanTheLimit_Violates([Values(3, 2, 0)] int limit)
    {
        UseSpec(new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8151Enabled = true, IsEip8298Enabled = true });
        Address[] helpers = [TestItem.AddressC, TestItem.AddressF];
        Prepare code = Prepare.EvmCode;
        foreach (Address helper in helpers)
        {
            DeployContract(helper, [(byte)Instruction.STOP, (byte)Instruction.DELEGATECALL]);
            code = code.PushData(helper).Op(Instruction.EXTCODESIZE).Op(Instruction.POP);
        }

        Transaction tx = SponsoredTx([.. EcRecoverCode(Eip8151Tests.CreateInput(OwnerKey)), .. code.Done]);
        Address[] dependencies = [OwnerKey.Address, .. helpers];
        bool admitted = limit >= dependencies.Length;

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx, maxCodeDependencies: limit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, admitted ? Is.Null : Is.EqualTo($"validation prefix relies on the code of more than {limit} accounts"));
            Assert.That(tracer.CodeDependencies.Select(d => d.Account), Is.EqualTo(dependencies.Take(limit)));
        }
    }

    private static readonly PrivateKey OwnerKey = TestItem.PrivateKeys[9];

    /// <summary>A static call to ecRecover with <paramref name="input"/>, leaving its output in the return buffer.</summary>
    private static byte[] EcRecoverCode(byte[] input) =>
        Prepare.EvmCode.DynamicCallWithInput(Instruction.STATICCALL, PrecompiledAddresses.ECRecover, 50_000, input).Op(Instruction.POP).Done;

    /// <summary>Code approving <paramref name="scope"/> only when ecRecover returns <paramref name="owner"/>'s address.</summary>
    /// <remarks>The output is copied past the input, so a withheld (empty) one compares as zero. An approval the
    /// context refuses reverts the frame, so a scope of zero is the rejection.</remarks>
    private static byte[] OwnerCheckCode(PrivateKey owner, FrameFlags scope)
    {
        const int outputOffset = 256;
        byte[] check = Prepare.EvmCode
            .Op(Instruction.RETURNDATASIZE).PushData(0).PushData(outputOffset).Op(Instruction.RETURNDATACOPY)
            .PushData(outputOffset).Op(Instruction.MLOAD).PushData(owner.Address).Op(Instruction.EQ)
            .PushData((byte)scope).Op(Instruction.MUL).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
        return [.. EcRecoverCode(Eip8151Tests.CreateInput(owner)), .. check];
    }

    [Test]
    public void Simulate_GasOpcode_OnlyPermittedBeforeACall([Values] bool beforeCall, [Values] bool sender)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        Prepare code = Prepare.EvmCode;
        code = beforeCall
            // STATICCALL operands with GAS forwarding the remaining gas, the idiom the caveat permits.
            ? code.PushData(0).PushData(0).PushData(0).PushData(0).PushData(sender ? IdentityPrecompile : TestItem.AddressC)
                .Op(Instruction.GAS).Op(Instruction.STATICCALL).Op(Instruction.POP)
            : code.Op(Instruction.GAS).Op(Instruction.POP);

        if (sender) DeployContract(Sender, ThenApprove(code), 1.Ether);
        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(sender ? FrameTx(0, SelfVerifyFrame()) : SponsoredTx(code.Done));

        Assert.That(tracer.Violated, Is.EqualTo(!beforeCall));
    }

    [Test]
    public void Simulate_SloadOfSenderStorage_Allowed()
    {
        byte[] code = Prepare.EvmCode
            .PushData(0).Op(Instruction.SLOAD).Op(Instruction.POP)
            .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
        DeployContract(Sender, code, 1.Ether);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(FrameTx(nonce: 0, SelfVerifyFrame()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.False);
            Assert.That(result.TransactionExecuted, Is.True);
        }
    }

    [Test]
    public void Simulate_SloadOutsideSenderStorage_RecordsViolation()
    {
        // A helper contract reading its own storage is the canonical code-carrying paymaster shape;
        // it adds a mutable-state dependency the pool cannot index, so it is rejected.
        DeployContract(TestItem.AddressC, Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).Op(Instruction.POP).Op(Instruction.STOP).Done);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(SponsoredTx(Prepare.EvmCode.StaticCall(TestItem.AddressC, 50_000).Op(Instruction.POP).Done));

        Assert.That(tracer.ViolationReason, Is.EqualTo("SLOAD outside tx.sender storage"));
    }

    [Test]
    public void Simulate_TimestampThroughExpiryVerifierHelper_IsRejected()
    {
        DeployContract(Eip8141Constants.ExpiryVerifierAddress, Eip8141Constants.ExpiryVerifierCode);
        byte[] code = Prepare.EvmCode
            .PushData(UInt256.MaxValue).PushData(0).Op(Instruction.MSTORE)
            .PushData(0).PushData(0).PushData(8).PushData(0)
            .PushData(Eip8141Constants.ExpiryVerifierAddress).PushData(30_000)
            .Op(Instruction.STATICCALL).Op(Instruction.POP).Done;

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(SponsoredTx(code));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.True);
            Assert.That(tracer.ViolationReason, Is.EqualTo("banned opcode TIMESTAMP in validation prefix"));
        }
    }

    [Test]
    public void Simulate_TimestampInCanonicalExpiryVerifier_Allowed()
    {
        DeployContract(Eip8141Constants.ExpiryVerifierAddress, Eip8141Constants.ExpiryVerifierCode);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        byte[] deadline = new byte[Eip8141Constants.ExpiryDataLength];
        BinaryPrimitives.WriteUInt64BigEndian(deadline, ulong.MaxValue);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress, gasLimit: 30_000, UInt256.Zero, deadline),
            SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.False);
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Payer, Is.EqualTo(Sender));
        }
    }

    [TestCase(false, false, TestName = "Simulate_RecentRootVerifyFrameOverRecentRootCode_ReadsItsSlotAndEntries")]
    [TestCase(true, true, TestName = "Simulate_RecentRootVerifyFrameOverOtherCode_RecordsViolation")]
    public void Simulate_RecentRootVerifyFrame_IsPermittedOnlyOverRecentRootCode(bool otherCode, bool violates)
    {
        byte[] code = Eip8272Constants.RecentRootCode.ToArray();
        DeployContract(Eip8272Constants.RecentRootAddress, otherCode ? [.. code, 0x00] : code);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.RecentRootVerify(100_000, CommitRecentRoot()), SelfVerifyFrame());

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx, RecentRootCurrentSlot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.EqualTo(violates));
            Assert.That(tracer.Payer, violates ? Is.Null : Is.EqualTo(Sender));
        }
    }

    [Test]
    public void Simulate_SlotnumOutsideTheRecentRootVerifyFrame_RecordsViolation()
    {
        DeployContract(Eip8272Constants.RecentRootAddress, Eip8272Constants.RecentRootCode.ToArray());
        byte[] code = Prepare.EvmCode.Op(Instruction.SLOTNUM).Op(Instruction.POP).Done;
        DeployContract(Sender, [.. code, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)], 1.Ether);
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.RecentRootVerify(100_000, CommitRecentRoot()), SelfVerifyFrame());

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx, RecentRootCurrentSlot);

        Assert.That(tracer.Violated, Is.True);
    }

    [TestCase(0, 0, false, TestName = "LoadOperationStorage_TupleDerivedKeyInTheTopLevelRecentRootFrame_IsPermitted")]
    [TestCase(1, 0, true, TestName = "LoadOperationStorage_KeyNoTupleDerives_RecordsViolation")]
    [TestCase(0, 1, true, TestName = "LoadOperationStorage_TupleDerivedKeyInANestedCall_RecordsViolation")]
    public void LoadOperationStorage_RecentRootStorage_IsReadableOnlyThroughItsOwnTupleKeysAtTheTopLevel(int slotOffset, int callDepth, bool violates)
    {
        DeployContract(Eip8272Constants.RecentRootAddress, Eip8272Constants.RecentRootCode.ToArray());
        (ValueHash256 sourceId, ulong slot, ValueHash256 root) = CommitRecentRoot();
        TxFrame frame = FrameTxTestFrames.RecentRootVerify(100_000, (sourceId, slot, root));
        FrameTxValidationTracer tracer = Tracer(FrameTx(nonce: 0, frame, SelfVerifyFrame()));
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(null!, Eip8272Constants.RecentRootAddress, Sender, null, callDepth, UInt256.Zero, frame.Data);

        ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(frame, isDeployFrame: false, Eip8272Constants.RecentRootAddress);
        tracer.StartOperation(0, Instruction.SLOAD, 50_000, in env);
        tracer.LoadOperationStorage(Eip8272Constants.RecentRootAddress, RecentRootStore.ReferenceCell(sourceId, slot + (ulong)slotOffset).Index, default);

        Assert.That(tracer.Violated, Is.EqualTo(violates), tracer.ViolationReason);
    }

    [Test]
    public void StartPrefixFrame_RecentRootVerifyFrameBeforeActivation_RecordsViolation()
    {
        DeployContract(Eip8272Constants.RecentRootAddress, Eip8272Constants.RecentRootCode.ToArray());
        TxFrame frame = FrameTxTestFrames.RecentRootVerify(100_000, CommitRecentRoot());
        FrameTxValidationTracer tracer = new(Sender, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Eip8141Prototype.Instance);

        ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(frame, isDeployFrame: false, Eip8272Constants.RecentRootAddress);

        Assert.That(tracer.Violated, Is.True);
    }

    [Test]
    public void Simulate_RecentRootVerifyFrameOverCodeThatNeverReadsTheSlot_RecordsViolation()
    {
        DeployContract(Eip8272Constants.RecentRootAddress, Prepare.EvmCode.Op(Instruction.STOP).Done);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.RecentRootVerify(100_000, CommitRecentRoot()), SelfVerifyFrame());

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx, RecentRootCurrentSlot);

        Assert.That(tracer.Violated, Is.True);
    }

    private const ulong RecentRootCurrentSlot = 1_001;

    private (ValueHash256 SourceId, ulong Slot, ValueHash256 Root) CommitRecentRoot()
    {
        ValueHash256 sourceId = RecentRootStore.SourceId(TestItem.AddressC, TestItem.KeccakA.ValueHash256);
        ValueHash256 root = TestItem.KeccakB.ValueHash256;
        ulong slot = RecentRootCurrentSlot - 1;
        _stateProvider.Set(RecentRootStore.ReferenceCell(sourceId, slot), RecentRootStore.EntryHash(sourceId, slot, root).ToUInt256());
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        return (sourceId, slot, root);
    }

    [Test]
    public void Simulate_ExceedingWallClockBound_AbortsTheInterpreter()
    {
        // The gas bound alone prices a prefix by opcode, not by wall clock; the deadline is what caps
        // work the gas schedule underprices, and it aborts rather than merely recording.
        DeployContract(Sender, Prepare.EvmCode.Op(Instruction.JUMPDEST).PushData(0).Op(Instruction.JUMP).Done, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());
        // Held still until the run starts, so the deadline is still ahead at the interpreter's first
        // cancellation poll and can only be crossed by a later one, mid-loop.
        PollTickingTimeProvider time = new();
        FrameTxValidationTracer tracer = Tracer(tx, TimeSpan.FromMicroseconds(1), time);
        Assert.That(tracer.TimedOut, Is.False, "the bound is measured from the tracer's own clock, which has not moved");

        time.StartTicking();

        Assert.Throws<OperationCanceledException>(() => Run(tx, tracer));
        Assert.That(tracer.TimedOut, Is.True);
    }

    [Test]
    public void Simulate_DeployFrameInstallsCodeAtTheSender_ResolvesTheDeployedAccountAsPayer()
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);
        Transaction tx = DeployTx(initCode);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
            // The simulation must not leave the deployment behind.
            Assert.That(_stateProvider.IsContract(deployed), Is.False);
        }
    }

    [Test]
    public void Simulate_DeployFrameInstallsCodeAwayFromTheSender_RecordsViolation()
    {
        FundAccount(Sender, 1.Ether);
        byte[] initCode = Prepare.EvmCode.ForInitOf(Prepare.EvmCode.Op(Instruction.STOP).Done).Done;
        InstallFactory(initCode);
        Transaction tx = FrameTx(nonce: 0, DeployFrame(initCode), SelfVerifyFrame());

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        Assert.That(tracer.ViolationReason, Does.Contain("CREATE outside tx.sender"));
    }

    [Test]
    public void Simulate_DeployFrameStoresToTheSenderStorage_Allowed()
    {
        byte[] initCode = Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.SSTORE)
            .ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);
        Transaction tx = DeployTx(initCode);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
        }
    }

    public enum ExistingSenderCode { Contract, Eip7702Delegation, Eip7851Delegation }

    [TestCase(ExistingSenderCode.Contract)]
    [TestCase(ExistingSenderCode.Eip7702Delegation)]
    [TestCase(ExistingSenderCode.Eip7851Delegation)]
    public void Simulate_DeployFrameCreatesOverAnExistingAccount_IsRejected(ExistingSenderCode existing)
    {
        DeployContract(TestItem.AddressE, ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] initCode = Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        Address deployed = InstallFactory(initCode);
        byte[] senderCode = existing switch
        {
            ExistingSenderCode.Contract => ApproveCode(FrameFlags.ApproveExecutionAndPayment),
            ExistingSenderCode.Eip7702Delegation => [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressE.Bytes],
            _ => Eip7851Constants.CreateEcdsaDisabledDelegation(TestItem.AddressE),
        };
        DeployContract(deployed, senderCode, 1.Ether);
        Transaction tx = DeployTx(initCode);

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("deploy frame targets an already-deployed tx.sender"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_DeployFrameWithExhaustedFactoryNonce_RecordsViolation()
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);
        _stateProvider.IncrementNonce(Factory, ulong.MaxValue - _stateProvider.GetNonce(Factory));
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        Assert.That(tracer.ViolationReason, Is.EqualTo("CREATE opened no creation frame"));
    }

    [Test]
    public void Simulate_VerifyFrameCreatesAContract_RecordsViolation()
    {
        // The carve-out belongs to the opening deploy frame alone.
        byte[] code = Prepare.EvmCode
            .Create(Prepare.EvmCode.Op(Instruction.STOP).Done, 0).Op(Instruction.POP)
            .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
        DeployContract(Sender, code, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, SelfVerifyFrame());

        (_, FrameTxValidationTracer tracer) = Simulate(tx);

        Assert.That(tracer.ViolationReason, Does.Contain("banned opcode CREATE"));
    }

    [TestCase(false, TestName = "a delegated factory is refused")]
    [TestCase(true, TestName = "a factory with code other than the EIP-7997 runtime code is refused")]
    public void Simulate_DeployFrameTargetingANonCanonicalFactory_RecordsViolation(bool extended)
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);
        DeployContract(TestItem.AddressC, Eip8141Constants.Eip7997FactoryCode);
        byte[] factoryCode = extended
            ? [.. Eip8141Constants.Eip7997FactoryCode, (byte)Instruction.STOP]
            : [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressC.Bytes];
        _stateProvider.InsertCode(Factory, factoryCode, Spec);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo($"deploy frame target {Factory} does not hold the EIP-7997 factory code"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    // Nothing journals the code cache, so a deposit outlives the rollback that discards the prefix. That the
    // node's own wiring keeps this off the main processing cache is covered by
    // FrameTxPrefixSimulatorCodeCacheTests, which can resolve the production simulator.
    [TestCase(false, TestName = "an accepted prefix deposits into the cache")]
    [TestCase(true, TestName = "a prefix rejected after the create deposits too")]
    public void Simulate_DeployFrameDeposit_EscapesTheRollbackIntoTheCodeCache(bool violates)
    {
        // The rejected case violates in the VERIFY frame behind the deploy frame, since the tracer aborts
        // the interpreter at the first violation and one before the create would stop it happening at all.
        byte[] deployedCode = violates
            ? Prepare.EvmCode.Op(Instruction.SELFBALANCE).Op(Instruction.POP)
                .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done
            : ApproveCode(FrameFlags.ApproveExecutionAndPayment);
        byte[] initCode = Prepare.EvmCode.ForInitOf(deployedCode).Done;
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);
        ValueHash256 depositedHash = Keccak.Compute(deployedCode).ValueHash256;

        StaticCodeCache given = new(MemoryAllowance.CodeCacheSize);

        FrameTxValidationTracer tracer = RunUnder(given, DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.EqualTo(violates), "the case must reject for the reason it claims");
            // Where it rejects is the property the shape exists for: after the create, not before it.
            Assert.That(tracer.ViolationReason, violates
                ? Does.Contain("banned opcode SELFBALANCE")
                : Is.Null);
            Assert.That(given.Get(in depositedHash), Is.Not.Null, "a deposit lands in the cache the env was given");
        }
    }

    private FrameTxValidationTracer RunUnder(ICodeCache codeCache, Transaction tx)
    {
        CacheCodeInfoRepository repository = new(_stateProvider, new EthereumPrecompileProvider(), codeCache);
        EthereumVirtualMachine machine = new(new TestBlockhashProvider(_specProvider), _specProvider, LimboLogs.Instance);
        ITransactionProcessor processor = new EthereumTransactionProcessor(
            BlobBaseFeeCalculator.Instance, _specProvider, _stateProvider, machine, repository, LimboLogs.Instance);
        Block block = Build.A.Block.WithNumber(1).WithBaseFeePerGas(0).WithTransactions(tx).WithGasLimit(30_000_000).TestObject;
        FrameTxValidationTracer tracer = new(tx.SenderAddress!, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);
        processor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
        try
        {
            processor.Process(tx, tracer, ExecutionOptions.FrameValidationPrefixOnly);
        }
        catch (OperationCanceledException)
        {
            // The tracer aborts on the violation this test deliberately provokes; the deposit already ran.
        }

        return tracer;
    }

    [Test]
    public void Simulate_DeployFrameLeavesTheSenderCodeless_Rejected()
    {
        // Without code at tx.sender the VERIFY frames behind the deploy frame would validate against
        // default code instead of the account being deployed.
        byte[] initCode = Prepare.EvmCode.Op(Instruction.STOP).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);
        Transaction tx = DeployTx(initCode);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("installed no code at tx.sender"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_DeployFrameBehindAnExpiryVerifyFrame_StillCarriesTheCarveOuts()
    {
        // OpensDeployPrefix accepts index 1 past an expiry-verify frame, and the SSTORE at tx.sender is
        // what proves the carve-outs were announced for that frame rather than only for index 0.
        DeployContract(Eip8141Constants.ExpiryVerifierAddress, Eip8141Constants.ExpiryVerifierCode);
        byte[] initCode = Prepare.EvmCode
            .PushData(1).PushData(0).Op(Instruction.SSTORE)
            .ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, ExpiryVerifyFrame(), DeployFrame(initCode), SelfVerifyFrame());
        tx.SenderAddress = deployed;

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
        }
    }

    [Test]
    public void Simulate_DeployFrameInstallingNothingOverADeployedSender_IsRejected()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        byte[] initCode = Prepare.EvmCode.Op(Instruction.STOP).Done;
        InstallFactory(initCode);
        Transaction tx = FrameTx(nonce: 0, DeployFrame(initCode), SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("deploy frame targets an already-deployed tx.sender"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [TestCase(1ul, 0ul, "deploy frame requires a zero transaction nonce")]
    [TestCase(0ul, 1ul, "deploy frame requires a zero tx.sender account nonce")]
    public void Simulate_DeployFrameWithANonZeroNonce_IsRejected(ulong txNonce, ulong accountNonce, string reason)
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);
        _stateProvider.IncrementNonce(deployed, accountNonce);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
        Transaction tx = DeployTx(initCode);
        tx.Nonce = txNonce;

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain(reason));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    private static IEnumerable<TestCaseData> InitCodeViolations(bool initcode)
    {
        static TestCaseData Case(string name, Prepare code, string reason) =>
            new TestCaseData(code.Done, reason).SetName($"Simulate_DeployFrameInitcode_{name}_RecordsViolation");

        yield return Case("CallsAContract", Prepare.EvmCode.Call(TestItem.AddressC, 50_000), "CALL in the code of a tx.sender the prefix deploys");
        yield return Case("CallsAPrecompile", Prepare.EvmCode.Call(IdentityPrecompile, 50_000), "CALL in the code of a tx.sender the prefix deploys");
        yield return Case("CallsTheSender", ZeroWords(5).Op(Instruction.ADDRESS).PushData(50_000).Op(Instruction.CALL), "CALL in the code of a tx.sender the prefix deploys");
        yield return Case("CallCodesAContract", Prepare.EvmCode.CallCode(TestItem.AddressC, 50_000), "CALLCODE in the code of a tx.sender the prefix deploys");
        yield return Case("DelegateCallsAContract", Prepare.EvmCode.DelegateCall(TestItem.AddressC, 50_000), "DELEGATECALL in the code of a tx.sender the prefix deploys");
        yield return Case("DelegateCallsAPrecompile", Prepare.EvmCode.DelegateCall(IdentityPrecompile, 50_000), "DELEGATECALL in the code of a tx.sender the prefix deploys");
        yield return Case("DelegateCallsTheSender", ZeroWords(4).Op(Instruction.ADDRESS).PushData(50_000).Op(Instruction.DELEGATECALL), "DELEGATECALL in the code of a tx.sender the prefix deploys");
        yield return Case("StaticCallsAContract", Prepare.EvmCode.StaticCall(TestItem.AddressC, 50_000),
            $"STATICCALL in the code of a tx.sender the prefix deploys to {TestItem.AddressC}, which is not a precompile permitted in the pure context");
        yield return Case("ReadsTheSenderCodeSize", Prepare.EvmCode.Op(Instruction.ADDRESS).Op(Instruction.EXTCODESIZE), "EXTCODESIZE in the code of a tx.sender the prefix deploys");
        yield return Case("ReadsTheSenderCodeHash", Prepare.EvmCode.Op(Instruction.ADDRESS).Op(Instruction.EXTCODEHASH), "EXTCODEHASH in the code of a tx.sender the prefix deploys");
        yield return Case("CopiesTheSenderCode", ZeroWords(3).Op(Instruction.ADDRESS).Op(Instruction.EXTCODECOPY), "EXTCODECOPY in the code of a tx.sender the prefix deploys");
        yield return Case("ReadsTheSenderBalance", Prepare.EvmCode.Op(Instruction.ADDRESS).Op(Instruction.BALANCE), "banned opcode BALANCE in validation prefix");
        yield return Case("ReadsItsOwnBalance", Prepare.EvmCode.Op(Instruction.SELFBALANCE), "banned opcode SELFBALANCE in validation prefix");
        yield return Case("ReadsGasForNoStaticCall", Prepare.EvmCode.Op(Instruction.GAS).Op(Instruction.POP),
            initcode ? "GAS not immediately followed by a CALL or STATICCALL in the initcode of tx.sender" : "GAS not immediately followed by a STATICCALL in the code of a tx.sender the prefix deploys");
        yield return Case("ReadsTheExecutionGasUsed", Prepare.EvmCode.PushData(0x0A).PushData(0).Op(Instruction.FRAMEPARAM), "FRAMEPARAM_EXECUTION_GAS_USED in the code of a tx.sender the prefix deploys");
        yield return Case("Creates", Prepare.EvmCode.Create([(byte)Instruction.STOP], 0), "banned opcode CREATE in validation prefix");
        yield return Case("Creates2", Prepare.EvmCode.Create2([(byte)Instruction.STOP], Salt, 0), "CREATE2 in the code of a tx.sender the prefix deploys");
        yield return Case("SelfDestructs", Prepare.EvmCode.Op(Instruction.ADDRESS).Op(Instruction.SELFDESTRUCT), "banned opcode SELFDESTRUCT in validation prefix");
    }

    [TestCaseSource(nameof(InitCodeViolations), new object[] { true })]
    public void Simulate_DeployFrameInitcodeBreakingAVerifyRule_RecordsViolation(byte[] prologue, string reason)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        byte[] initCode = [.. prologue, .. Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done];
        FundAccount(InstallFactory(initCode), 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(reason));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [TestCaseSource(nameof(InitCodeViolations), new object[] { false })]
    public void Simulate_VerifyFrameOfADeployedSenderBreakingAVerifyRule_RecordsViolation(byte[] prologue, string reason)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);
        byte[] runtimeCode = [.. prologue, .. ApproveCode(FrameFlags.ApproveExecutionAndPayment)];
        byte[] initCode = Prepare.EvmCode.ForInitOf(runtimeCode).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        Assert.That(tracer.ViolationReason, Is.EqualTo(reason));
    }

    [Test]
    public void Simulate_DeployFrameInitcodeUsingTCreate_RecordsViolation()
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip8360Enabled = true });
        byte[] initCode = [.. Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).Op(Instruction.TCREATE).Done,
            .. Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done];
        FundAccount(InstallFactory(initCode), 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        Assert.That(tracer.ViolationReason, Is.EqualTo("banned opcode TCREATE in validation prefix"));
    }

    private static IEnumerable<TestCaseData> AllowedInitCode()
    {
        yield return new TestCaseData((object)Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).PushData(IdentityPrecompile)
                .Op(Instruction.GAS).Op(Instruction.STATICCALL).Op(Instruction.POP).Done)
            .SetName("Simulate_DeployFrameInitcodeStaticCallsAPrecompileWithGas_ResolvesTheSender");
        yield return new TestCaseData((object)Prepare.EvmCode.PushData(0x01).PushData(0).Op(Instruction.FRAMEPARAM).Op(Instruction.POP).Done)
            .SetName("Simulate_DeployFrameInitcodeReadsAFrameExecutionGasLimit_ResolvesTheSender");
        yield return new TestCaseData((object)Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.SSTORE).PushData(0).Op(Instruction.SLOAD).Op(Instruction.POP).Done)
            .SetName("Simulate_DeployFrameInitcodeUsesTheSenderStorage_ResolvesTheSender");
    }

    [TestCaseSource(nameof(AllowedInitCode))]
    public void Simulate_DeployFrameInitcodeWithinTheVerifyRules_ResolvesTheSender(byte[] prologue)
    {
        byte[] initCode = [.. prologue, .. Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done];
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
        }
    }

    [TestCase(0x0A, "FRAMEPARAM_EXECUTION_GAS_USED in the code of a tx.sender the prefix deploys", TestName = "Simulate_DeployFrameInitcodeReadsTheExecutionGasUsedOfAnEarlierFrame_RecordsViolation")]
    [TestCase(0x0B, null, TestName = "Simulate_DeployFrameInitcodeReadsTheStateGasUsedOfAnEarlierFrame_ResolvesTheSender")]
    public void Simulate_DeployFrameInitcodeReadingAnEarlierFrame_IsRefusedOnlyForTheExecutionGasUsed(byte param, string? reason)
    {
        DeployContract(Eip8141Constants.ExpiryVerifierAddress, Eip8141Constants.ExpiryVerifierCode);
        byte[] initCode = Prepare.EvmCode
            .PushData(param).PushData(0).Op(Instruction.FRAMEPARAM).Op(Instruction.POP)
            .ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, ExpiryVerifyFrame(), DeployFrame(initCode), SelfVerifyFrame());
        tx.SenderAddress = deployed;

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(reason));
            Assert.That(tracer.Payer, Is.EqualTo(reason is null ? deployed : null));
        }
    }

    [Test]
    public void Simulate_DeployFrameDelegatingTheSenderToAnExistingWallet_ResolvesTheSenderAsPayer()
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip7851Enabled = true });
        DeployContract(TestItem.AddressE, ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] initCode = Prepare.EvmCode.SETSELFDELEGATE(TestItem.AddressE).Done;
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
            Assert.That(tracer.CodeDependencies, Is.Empty);
        }
    }

    [Test]
    public void Simulate_DeployFrameDelegatingTheSenderToTheDefaultAccount_ResolvesAKeyedSenderThroughTheKeystore()
    {
        UseKeystoreSpec();
        byte[] initCode = Prepare.EvmCode.SETSELFDELEGATE(Eip8141Constants.DefaultAccountAddress).Done;
        Address deployed = InstallFactory(initCode);
        Eip8141KeystoreContracts.Deploy(_stateProvider, Spec);
        Eip8141KeystoreContracts.AddRow(_stateProvider, Spec, deployed, Eip8141KeystoreContracts.KeyId(WalletKey.Address));
        FundAccount(deployed, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, [FrameTxTestFrames.Secp256k1Proof(WalletKey.Address), DeployFrame(initCode),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address))]);
        tx.SenderAddress = deployed;
        FrameTxTestFrames.SignSecp256k1(tx, WalletKey);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
        }
    }

    [Test]
    public void Simulate_DeployFrameInitcodeStaticCallsEcRecover_IsBannedOnlyUnderEip8151([Values] bool eip8151)
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip8151Enabled = eip8151 });
        byte[] initCode = [.. Prepare.EvmCode.StaticCall(PrecompiledAddresses.ECRecover, 50_000).Op(Instruction.POP).Done,
            .. Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done];
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            if (eip8151)
            {
                Assert.That(tracer.ViolationReason, Is.EqualTo($"STATICCALL in the code of a tx.sender the prefix deploys to {PrecompiledAddresses.ECRecover}, which is not a precompile permitted in the pure context"));
                Assert.That(tracer.Payer, Is.Null);
            }
            else
            {
                Assert.That(tracer.ViolationReason, Is.Null);
                Assert.That(tracer.Payer, Is.EqualTo(deployed));
            }
        }
    }

    private const ulong MaxPrefixStateGas = 500_000;
    private const uint AddSignerSelector = 0x994a1d77;
    private const uint AuthenticateSelector = 0x1b78af85;
    private const uint AuthenticateTransactionSelector = 0xf3971b05;
    private const uint SignerSelector = 0x3e8df244;
    private const uint SignerCountSelector = 0x46f6dce2;
    private const string NotAKeystoreCallOfTheInitcode = "call to KEYSTORE by the initcode of tx.sender that is not an addSigner CALL or an authenticateTransaction STATICCALL about tx.sender";

    private static readonly byte[] FirstId = Eip8141KeystoreContracts.KeyId(WalletKey.Address);
    private static readonly byte[] SecondId = Eip8141KeystoreContracts.KeyId(TestItem.AddressD);

    private static byte[] AddSignerInput(byte[] id)
    {
        byte[] input = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(input, AddSignerSelector);
        id.CopyTo(input, 4);
        Eip8141KeystoreContracts.AuthenticatorAddress.Bytes.CopyTo(input.AsSpan(80));
        return input;
    }

    private static Prepare AddSigner(Prepare code, byte[] id, bool forwardAllGas = false) =>
        WithKeystoreCall(code, AddSignerInput(id), Instruction.CALL, forwardAllGas).Op(Instruction.POP);

    /// <summary>Calls <c>KEYSTORE</c> with <paramref name="input"/>, whose first argument word becomes the address of the initcode, which is tx.sender.</summary>
    private static Prepare CallAboutItself(Prepare code, byte[] input, Instruction callType = Instruction.STATICCALL, bool forwardAllGas = false) =>
        KeystoreCallOverMemory(code.StoreDataInMemory(0, input).Op(Instruction.ADDRESS).PushData(4).Op(Instruction.MSTORE), input.Length, callType, forwardAllGas).Op(Instruction.POP);

    private static byte[] ViewInput(uint selector, int length = 100)
    {
        byte[] input = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(input, selector);
        return input;
    }

    private static Prepare AuthenticateItself(Prepare code, bool forwardAllGas = false) =>
        CallAboutItself(code, Eip8141DefaultCode.EncodeAuthenticateTransaction(Address.Zero, Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address)), forwardAllGas: forwardAllGas);

    private (TransactionResult Result, FrameTxValidationTracer Tracer, Address Deployed) SimulateInitCodeCallingTheKeystore(byte[] prologue, byte[]? keystoreCode = null)
    {
        UseKeystoreSpec();
        Eip8141KeystoreContracts.Deploy(_stateProvider, Spec, keystoreCode);
        byte[] initCode = [.. prologue, .. Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done];
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);

        Transaction tx = FrameTx(nonce: 0, DeployFrame(initCode, stateGasLimit: MaxPrefixStateGas), SelfVerifyFrame());
        tx.SenderAddress = deployed;
        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);
        return (result, tracer, deployed);
    }

    private static IEnumerable<TestCaseData> AcceptedKeystoreCallsOfTheInitcode()
    {
        static TestCaseData Case(string name, Prepare code) => new TestCaseData((object)code.Done).SetName($"Simulate_DeployFrameInitcode_{name}_IsAdmittedAndIndexedUnderTheKeystore");

        yield return Case("AddsASigner", AddSigner(Prepare.EvmCode, FirstId));
        yield return Case("AuthenticatesItself", AuthenticateItself(Prepare.EvmCode));
        yield return Case("AddsASignerThenAuthenticatesItself", AuthenticateItself(AddSigner(Prepare.EvmCode, FirstId)));
        yield return Case("CallsInAnyOrderAnyNumberOfTimes",
            AuthenticateItself(AuthenticateItself(AddSigner(AuthenticateItself(AddSigner(AuthenticateItself(Prepare.EvmCode), FirstId)), SecondId))));
        yield return Case("AddsTwoSignersWithDifferentIds", AddSigner(AddSigner(Prepare.EvmCode, FirstId), SecondId));
        yield return Case("ReadsGasBeforeAddSigner", AddSigner(Prepare.EvmCode, FirstId, forwardAllGas: true));
        yield return Case("ReadsGasBeforeAuthenticateTransaction", AuthenticateItself(Prepare.EvmCode, forwardAllGas: true));
        yield return Case("AddsTheSameSignerTwiceAndHandlesTheRevert", AddSigner(AddSigner(Prepare.EvmCode, FirstId), FirstId));
        yield return Case("AddsASignerWithAZeroIdAndHandlesTheRevert", AddSigner(Prepare.EvmCode, new byte[32]));
        yield return Case("AddsASignerWithDirtyPaddingAndHandlesTheRevert",
            WithKeystoreCall(Prepare.EvmCode, [.. AddSignerInput(FirstId)[..36], .. new byte[12], 0xff, .. new byte[19], .. AddSignerInput(FirstId)[68..]], Instruction.CALL).Op(Instruction.POP));
        yield return Case("AddsASignerWithATruncatedInputAndHandlesTheRevert", WithKeystoreCall(Prepare.EvmCode, ViewInput(AddSignerSelector, 4), Instruction.CALL).Op(Instruction.POP));
    }

    [TestCaseSource(nameof(AcceptedKeystoreCallsOfTheInitcode))]
    public void Simulate_DeployFrameInitcodeCallingTheKeystore_IsAdmittedAndIndexedUnderTheKeystore(byte[] prologue)
    {
        (TransactionResult result, FrameTxValidationTracer tracer, Address deployed) = SimulateInitCodeCallingTheKeystore(prologue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
            Assert.That(tracer.MadeKeystoreCall, Is.True);
        }
    }

    [Test]
    public void Simulate_DeployFrameInitcodeWritingTheFirstRowOfAKeyedAccount_ResolvesItThroughTheDefaultCode()
    {
        UseKeystoreSpec();
        Eip8141KeystoreContracts.Deploy(_stateProvider, Spec);
        byte[] initCode = [.. AuthenticateItself(AddSigner(Prepare.EvmCode, FirstId)).SETSELFDELEGATE(Eip8141Constants.DefaultAccountAddress).Done];
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);
        Transaction tx = FrameTx(nonce: 0, [FrameTxTestFrames.Secp256k1Proof(WalletKey.Address), DeployFrame(initCode, stateGasLimit: MaxPrefixStateGas),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address))]);
        tx.SenderAddress = deployed;
        FrameTxTestFrames.SignSecp256k1(tx, WalletKey);

        (TransactionResult result, FrameTxValidationTracer tracer) = SimulateAllowingAbort(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
            Assert.That(tracer.MadeKeystoreCall, Is.True);
        }
    }

    private static IEnumerable<TestCaseData> RefusedKeystoreCallsOfTheInitcode()
    {
        static TestCaseData Case(string name, Prepare code, string reason) =>
            new TestCaseData(code.Done, reason).SetName($"Simulate_DeployFrameInitcode_{name}_IsRefused");

        yield return Case("CallsTheKeystoreWithoutAnAddSignerInput", Prepare.EvmCode.Call(Eip8141Constants.KeystoreAddress, 50_000), NotAKeystoreCallOfTheInitcode);
        yield return Case("CallsKeystoreWithTheSelectorOfSignerCount", WithKeystoreCall(Prepare.EvmCode, ViewInput(SignerCountSelector), Instruction.CALL), NotAKeystoreCallOfTheInitcode);
        yield return Case("CallsKeystoreWithTheSelectorOfAuthenticateTransaction", CallAboutItself(Prepare.EvmCode, ViewInput(AuthenticateTransactionSelector), Instruction.CALL), NotAKeystoreCallOfTheInitcode);
        yield return Case("CallsKeystoreWithoutInput", WithKeystoreCall(Prepare.EvmCode, [], Instruction.CALL), NotAKeystoreCallOfTheInitcode);
        yield return Case("StaticCallsKeystoreWithTheSelectorOfAddSigner", CallAboutItself(Prepare.EvmCode, ViewInput(AddSignerSelector)), NotAKeystoreCallOfTheInitcode);
        yield return Case("StaticCallsKeystoreWithTheSelectorOfAuthenticate", CallAboutItself(Prepare.EvmCode, ViewInput(AuthenticateSelector)), NotAKeystoreCallOfTheInitcode);
        yield return Case("StaticCallsKeystoreWithTheSelectorOfSigner", CallAboutItself(Prepare.EvmCode, ViewInput(SignerSelector)), NotAKeystoreCallOfTheInitcode);
        yield return Case("StaticCallsKeystoreWithTheSelectorOfSignerCount", CallAboutItself(Prepare.EvmCode, ViewInput(SignerCountSelector)), NotAKeystoreCallOfTheInitcode);
        yield return Case("StaticCallsAuthenticateTransactionWithAShortInput", CallAboutItself(Prepare.EvmCode, ViewInput(AuthenticateTransactionSelector, 35)), NotAKeystoreCallOfTheInitcode);
        yield return Case("StaticCallsAuthenticateTransactionAboutAnotherAccount",
            WithKeystoreCall(Prepare.EvmCode, Eip8141DefaultCode.EncodeAuthenticateTransaction(TestItem.AddressC, Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address))).Op(Instruction.POP), NotAKeystoreCallOfTheInitcode);
        yield return Case("CallsKeystoreWithValue", WithKeystoreCall(Prepare.EvmCode, AddSignerInput(FirstId), Instruction.CALL, value: 1), "value-carrying CALL in validation prefix");
        yield return Case("CallCodesKeystore", Prepare.EvmCode.CallCode(Eip8141Constants.KeystoreAddress, 50_000), "CALLCODE in the code of a tx.sender the prefix deploys");
        yield return Case("DelegateCallsKeystore", Prepare.EvmCode.DelegateCall(Eip8141Constants.KeystoreAddress, 50_000), "DELEGATECALL in the code of a tx.sender the prefix deploys");
        yield return Case("CallsAnotherAddressAfterCallingKeystore", Prepare.EvmCode.Call(TestItem.AddressC, 50_000), "CALL in the code of a tx.sender the prefix deploys");
        yield return Case("ReadsGasBeforeSomethingThatIsNoCall", AddSigner(Prepare.EvmCode, FirstId).Op(Instruction.GAS).Op(Instruction.POP),
            "GAS not immediately followed by a CALL or STATICCALL in the initcode of tx.sender");
    }

    [TestCaseSource(nameof(RefusedKeystoreCallsOfTheInitcode))]
    public void Simulate_DeployFrameInitcodeBreakingARuleOfTheKeystoreCalls_IsRefused(byte[] prologue, string reason)
    {
        DeployContract(TestItem.AddressC, Prepare.EvmCode.Op(Instruction.STOP).Done);

        (_, FrameTxValidationTracer tracer, _) = SimulateInitCodeCallingTheKeystore(prologue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(reason));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_DeployFrameInitcodeCallingAKeystoreThatIsNotCanonical_IsRefused([Values] KeystoreRefusal refusal, [Values] bool addSigner)
    {
        byte[] prologue = (addSigner ? AddSigner(Prepare.EvmCode, FirstId) : AuthenticateItself(Prepare.EvmCode)).Done;

        (_, FrameTxValidationTracer tracer, _) = SimulateInitCodeCallingTheKeystore(prologue,
            refusal == KeystoreRefusal.NonCanonicalCode ? [.. Eip8141KeystoreContracts.KeystoreCode, (byte)Instruction.STOP] : []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo("KEYSTORE does not hold the canonical code"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_DeployFrameAuthenticatorCallingTheKeystoreAboutTheSender_IsRefused()
    {
        byte[] input = Eip8141DefaultCode.EncodeAuthenticateTransaction(Address.Zero, Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address));
        DeployContract(Authenticator, [.. KeystoreCallOverMemory(Prepare.EvmCode.StoreDataInMemory(0, input).Op(Instruction.ORIGIN).PushData(4).Op(Instruction.MSTORE), input.Length, Instruction.STATICCALL).Op(Instruction.POP).Done,
            .. Prepare.EvmCode.PushData(1).PushData(0).Op(Instruction.MSTORE).PushData(32).PushData(0).Op(Instruction.RETURN).Done]);
        byte[] prologue = CallAboutItself(Prepare.EvmCode, Eip8141DefaultCode.EncodeAuthenticateTransaction(Address.Zero, Authenticator.Bytes)).Done;

        (_, FrameTxValidationTracer tracer, _) = SimulateInitCodeCallingTheKeystore(prologue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Does.Contain("disallowed target"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_CodeInTheKeystoreCallOfTheInitcode_FollowsTheRulesOfTheVerifyFrame([Values] AuthenticatorBehavior behavior)
    {
        DeployContract(Authenticator, AuthenticatorCode(behavior));
        DeployContract(Callee, CalleeCode(behavior));
        if (behavior == AuthenticatorBehavior.CallsADelegatedAccount) DeployContract(TestItem.AddressC, [.. Eip7702Constants.DelegationHeader, .. Callee.Bytes]);
        byte[] prologue = CallAboutItself(Prepare.EvmCode, Eip8141DefaultCode.EncodeAuthenticateTransaction(Address.Zero, Authenticator.Bytes)).Done;

        (_, FrameTxValidationTracer tracer, Address deployed) = SimulateInitCodeCallingTheKeystore(prologue);

        string? expected = ExpectedViolation(behavior);
        if (expected is null)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tracer.ViolationReason, Is.Null);
                Assert.That(tracer.Payer, Is.EqualTo(deployed));
            }
        }
        else
        {
            Assert.That(tracer.ViolationReason, Does.Contain(expected));
        }
    }

    public enum HaltPlacement { BeforeTheKeystoreCall, DuringTheKeystoreCall, AfterTheKeystoreCall, WithoutAKeystoreCall }

    [Test]
    public void Simulate_DeployFrameInitcodeWithASwallowedHalt_IsRefusedWithOrWithoutAKeystoreCall([Values] HaltPlacement placement)
    {
        static Prepare failingPrecompile(Prepare code) => HaltingCall(code, precompile: true).Op(Instruction.POP);
        byte[] prologue = placement switch
        {
            HaltPlacement.BeforeTheKeystoreCall => AddSigner(failingPrecompile(Prepare.EvmCode), FirstId).Done,
            HaltPlacement.AfterTheKeystoreCall => failingPrecompile(AddSigner(Prepare.EvmCode, FirstId)).Done,
            HaltPlacement.DuringTheKeystoreCall => WithKeystoreCall(Prepare.EvmCode, AddSignerInput(FirstId), Instruction.CALL, gas: 1_000).Op(Instruction.POP).Done,
            _ => failingPrecompile(Prepare.EvmCode).Done,
        };

        (_, FrameTxValidationTracer tracer, _) = SimulateInitCodeCallingTheKeystore(prologue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Does.StartWith("a call halted exceptionally").And.EndWith("in the validation prefix"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    public enum PrecompileFailure { OutOfGas, InvalidInput }

    [Test]
    public void Simulate_DeployFrameInitcodeHandlingAFailedPrecompileCall_IsRefused([Values] PrecompileFailure failure)
    {
        Prepare handledFailure = failure == PrecompileFailure.OutOfGas
            ? Prepare.EvmCode.PushData(0).PushData(0).PushData(32).PushData(0).PushData(IdentityPrecompile).PushData(1).Op(Instruction.STATICCALL).Op(Instruction.POP)
            : HaltingCall(Prepare.EvmCode, precompile: true).Op(Instruction.POP);
        byte[] initCode = [.. handledFailure.Done, .. Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done];
        FundAccount(InstallFactory(initCode), 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo(OutOfGasHalt));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_DeployFrameInstallingAnEip7702DelegationIndicator_IsRefused()
    {
        DeployContract(TestItem.AddressE, ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] initCode = Prepare.EvmCode.ForInitOf([.. Eip7702Constants.DelegationHeader, .. TestItem.AddressE.Bytes]).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo("a call halted exceptionally with InvalidCode in the validation prefix"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_DeployFrameWhoseFactoryIsTheBeneficiary_IsJudgedAsUnderAnyOtherBeneficiary()
    {
        byte[] initCode = Prepare.EvmCode.ForInitOf(ApproveCode(FrameFlags.ApproveExecutionAndPayment)).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);
        Transaction tx = DeployTx(initCode);
        FrameTxValidationTracer tracer = Tracer(tx);
        FrameTxValidationTracer tracerWithTheFactoryAsBeneficiary = Tracer(tx);

        TransactionResult simulated = RunWith(tx, tracer);
        TransactionResult simulatedWithTheFactoryAsBeneficiary = RunWith(tx, tracerWithTheFactoryAsBeneficiary, Factory);
        ulong leastGas = LeastAdmittedVerifyGas(Beneficiary, gas => DeployTx(initCode, gas));
        ulong leastGasWithTheFactoryAsBeneficiary = LeastAdmittedVerifyGas(Factory, gas => DeployTx(initCode, gas));
        ulong leastExecutedGas = LeastExecutedGas(Beneficiary, gas => DeployTx(initCode, gas));
        ulong leastExecutedGasWithTheFactoryAsBeneficiary = LeastExecutedGas(Factory, gas => DeployTx(initCode, gas));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulated.TransactionExecuted, Is.True, simulated.ErrorDescription);
            Assert.That(simulatedWithTheFactoryAsBeneficiary.TransactionExecuted, Is.True, simulatedWithTheFactoryAsBeneficiary.ErrorDescription);
            Assert.That(tracerWithTheFactoryAsBeneficiary.Payer, Is.EqualTo(tracer.Payer).And.EqualTo(tx.SenderAddress));
            Assert.That(leastGas, Is.LessThan(100_000));
            Assert.That(leastGasWithTheFactoryAsBeneficiary, Is.EqualTo(leastGas));
            Assert.That(leastExecutedGas, Is.EqualTo(leastGas));
            Assert.That(leastExecutedGasWithTheFactoryAsBeneficiary, Is.LessThan(leastExecutedGas));
        }
    }

    [Test]
    public void Simulate_DeployFrameThatDeploysOnlyIfACallRunsOutOfGasWithTheFactoryCold_IsRefusedWhoeverTheBeneficiaryIs([Values] bool factoryIsBeneficiary)
    {
        const ulong deployFrameGas = 72_000;
        byte[] initCode = DeploysOnlyIfACallRunsOutOfGas();
        FundAccount(InstallFactory(initCode), 1.Ether);
        Transaction tx = DeployTx(initCode, deployFrameGas);
        FrameTxValidationTracer tracer = Tracer(tx);

        TransactionResult executedWithTheFactoryCold = ExecuteWith(DeployTx(initCode, deployFrameGas), Beneficiary);
        TransactionResult executedWithTheFactoryWarm = ExecuteWith(DeployTx(initCode, deployFrameGas), Factory);
        try
        {
            RunWith(tx, tracer, factoryIsBeneficiary ? Factory : Beneficiary);
        }
        catch (OperationCanceledException)
        {
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(executedWithTheFactoryCold.TransactionExecuted, Is.True, executedWithTheFactoryCold.ErrorDescription);
            Assert.That(executedWithTheFactoryWarm.TransactionExecuted, Is.False);
            Assert.That(tracer.ViolationReason, Is.EqualTo(OutOfGasHalt));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    private const int IdentityInputLength = 4096 * 32;

    private static byte[] DeploysOnlyIfACallRunsOutOfGas()
    {
        byte[] approve = ApproveCode(FrameFlags.ApproveExecutionAndPayment);
        return Prepare.EvmCode.StoreDataInMemory(0, approve)
            .PushData(0).PushData(0).PushData(IdentityInputLength).PushData(0).PushData(IdentityPrecompile).PushData(1_000_000).Op(Instruction.STATICCALL)
            .Op(Instruction.ISZERO).PushData(approve.Length).Op(Instruction.MUL).PushData(0).Op(Instruction.RETURN).Done;
    }

    public enum KeystoreSlot { CountsOfTheSender, RowOfTheCallId, RowOfAnotherId, CountsOfAnotherAccount, RowOfAnotherAccount }

    private FrameTxValidationTracer TracerInTheDeployFrame(out Address deployed)
    {
        UseKeystoreSpec();
        Eip8141KeystoreContracts.Deploy(_stateProvider, Spec);
        deployed = InstallFactory(DeployedInitCode);
        FrameTxValidationTracer tracer = new(deployed, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec);
        ((IFrameTxPrefixTracer)tracer).StartPrefixFrame(DeployFrame(DeployedInitCode), isDeployFrame: true, Factory);
        return tracer;
    }

    private static readonly byte[] DeployedInitCode = [(byte)Instruction.STOP];

    private static void CallTheKeystoreFromTheInitcode(FrameTxValidationTracer tracer, Address deployed, Instruction callType, byte[] input)
    {
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(new CodeInfo(DeployedInitCode), deployed, Factory, null, callDepth: 1, UInt256.Zero, ReadOnlyMemory<byte>.Empty);
        tracer.StartOperation(0, callType, 100_000, env);
        byte[][] topFirst = callType == Instruction.CALL
            ? [[0], Eip8141Constants.KeystoreAddress.Bytes.ToArray(), [0], [0], [0], [0], [0]]
            : [[0], Eip8141Constants.KeystoreAddress.Bytes.ToArray(), [0], [0], [0], [0]];
        tracer.SetOperationStack(new TraceStack(topFirst.Reverse().SelectMany(word => new byte[32 - word.Length].Concat(word)).ToArray()));
        tracer.ReportAction(100_000, UInt256.Zero, deployed, Eip8141Constants.KeystoreAddress, input, callType == Instruction.CALL ? ExecutionType.CALL : ExecutionType.STATICCALL);
    }

    [Test]
    public void StorageOperation_InTheAddSignerCallOfTheInitcode_IsRefusedUnlessItIsTheCountsOrTheRowOfTheSender([Values] KeystoreSlot slot, [Values] bool write)
    {
        FrameTxValidationTracer tracer = TracerInTheDeployFrame(out Address deployed);
        CallTheKeystoreFromTheInitcode(tracer, deployed, Instruction.CALL, AddSignerInput(FirstId));
        UInt256 index = slot switch
        {
            KeystoreSlot.CountsOfTheSender => Eip8141KeystoreContracts.CountsSlot(deployed),
            KeystoreSlot.RowOfTheCallId => Eip8141KeystoreContracts.RowSlot(deployed, FirstId),
            KeystoreSlot.RowOfAnotherId => Eip8141KeystoreContracts.RowSlot(deployed, SecondId),
            KeystoreSlot.CountsOfAnotherAccount => Eip8141KeystoreContracts.CountsSlot(TestItem.AddressC),
            _ => Eip8141KeystoreContracts.RowSlot(TestItem.AddressC, FirstId),
        };
        Assert.That(tracer.ViolationReason, Is.Null);

        if (write) tracer.SetOperationStorage(Eip8141Constants.KeystoreAddress, index, [1], default);
        else tracer.LoadOperationStorage(Eip8141Constants.KeystoreAddress, index, default);

        Assert.That(tracer.Violated, Is.EqualTo(slot is not (KeystoreSlot.CountsOfTheSender or KeystoreSlot.RowOfTheCallId)), tracer.ViolationReason);
    }

    [Test]
    public void LoadOperationStorage_InAnAuthenticateTransactionCallOfTheInitcode_ReadsOneRowPerCall([Values] bool inANewCall)
    {
        FrameTxValidationTracer tracer = TracerInTheDeployFrame(out Address deployed);
        byte[] input = Eip8141DefaultCode.EncodeAuthenticateTransaction(deployed, Eip8141KeystoreContracts.TransactionAuth(WalletKey.Address));
        CallTheKeystoreFromTheInitcode(tracer, deployed, Instruction.STATICCALL, input);
        tracer.LoadOperationStorage(Eip8141Constants.KeystoreAddress, 1, default);
        tracer.LoadOperationStorage(Eip8141Constants.KeystoreAddress, 1, default);
        Assert.That(tracer.ViolationReason, Is.Null);

        if (inANewCall)
        {
            tracer.ReportActionEnd(0, ReadOnlyMemory<byte>.Empty);
            CallTheKeystoreFromTheInitcode(tracer, deployed, Instruction.STATICCALL, input);
        }

        tracer.LoadOperationStorage(Eip8141Constants.KeystoreAddress, 2, default);

        Assert.That(tracer.Violated, Is.EqualTo(!inANewCall), tracer.ViolationReason);
    }

    [Test]
    public void StaticCall_InAKeystoreCallOfTheInitcode_IsRefusedInAddSignerAndAllowedInAuthenticateTransaction([Values] bool addSigner)
    {
        FrameTxValidationTracer tracer = TracerInTheDeployFrame(out Address deployed);
        DeployContract(Authenticator, AuthenticatorCode(AuthenticatorBehavior.CallsAContract));
        byte[] input = addSigner ? AddSignerInput(FirstId) : Eip8141DefaultCode.EncodeAuthenticateTransaction(deployed, Authenticator.Bytes);
        CallTheKeystoreFromTheInitcode(tracer, deployed, addSigner ? Instruction.CALL : Instruction.STATICCALL, input);
        Assert.That(tracer.ViolationReason, Is.Null);
        using ExecutionEnvironment env = ExecutionEnvironment.Rent(new CodeInfo(Eip8141KeystoreContracts.KeystoreCode), Eip8141Constants.KeystoreAddress, deployed, null, callDepth: 2, UInt256.Zero, ReadOnlyMemory<byte>.Empty);

        tracer.StartOperation(0, Instruction.STATICCALL, 100_000, env);
        tracer.SetOperationStack(new TraceStack(((byte[])[.. new byte[4 * 32], .. new byte[12], .. Authenticator.Bytes, .. new byte[32]]).AsMemory()));

        Assert.That(tracer.Violated, Is.EqualTo(addSigner), tracer.ViolationReason);
    }

    [Test]
    public void Simulate_DeployFrameInitcodeWhoseAuthenticatorCallsNineAccounts_IsAdmitted()
    {
        const int callees = 9;
        DeployContract(Authenticator, AuthenticatorCalling([.. Enumerable.Range(0, callees).Select(CalleeAt)]));
        for (int i = 0; i < callees; i++) DeployContract(CalleeAt(i), Prepare.EvmCode.Op(Instruction.STOP).Done);
        byte[] prologue = CallAboutItself(Prepare.EvmCode, Eip8141DefaultCode.EncodeAuthenticateTransaction(Address.Zero, Authenticator.Bytes)).Done;

        (_, FrameTxValidationTracer tracer, Address deployed) = SimulateInitCodeCallingTheKeystore(prologue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
        }
    }

    public enum DeployedDelegate { Codeless, Precompile, Delegated }

    [TestCase(DeployedDelegate.Codeless)]
    [TestCase(DeployedDelegate.Precompile)]
    [TestCase(DeployedDelegate.Delegated)]
    public void Simulate_DeployFrameDelegatingTheSenderToANonContract_RecordsViolation(DeployedDelegate kind)
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip7851Enabled = true });
        DeployContract(TestItem.AddressE, ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(TestItem.AddressF, [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressE.Bytes]);
        Address delegateAddress = kind switch
        {
            DeployedDelegate.Codeless => TestItem.AddressC,
            DeployedDelegate.Precompile => IdentityPrecompile,
            _ => TestItem.AddressF,
        };
        byte[] initCode = Prepare.EvmCode.SETSELFDELEGATE(delegateAddress).Done;
        FundAccount(InstallFactory(initCode), 1.Ether);

        (_, FrameTxValidationTracer tracer) = SimulateAllowingAbort(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo($"deploy frame delegated tx.sender to {delegateAddress}, which is not an undelegated contract"));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_DeployFrameDelegatingTheSenderToADelegatingWallet_RecordsTheWalletAsACodeDependency()
    {
        UseSpec(new OverridableReleaseSpec(Bogota.Instance) { IsEip8141Enabled = true, IsEip7851Enabled = true, IsEip8298Enabled = true });
        byte[] wallet = [.. ApproveCode(FrameFlags.ApproveExecutionAndPayment), (byte)Instruction.DELEGATECALL];
        DeployContract(TestItem.AddressE, wallet);
        byte[] initCode = Prepare.EvmCode.SETSELFDELEGATE(TestItem.AddressE).Done;
        Address deployed = InstallFactory(initCode);
        FundAccount(deployed, 1.Ether);

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(DeployTx(initCode));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.Null);
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(deployed));
            Assert.That(tracer.CodeDependencies, Is.EqualTo(new[] { new FrameTxCodeDependency(TestItem.AddressE, ValueKeccak.Compute(wallet)) }));
        }
    }

    [Test]
    public void Simulate_AbortedInsideAChildFrame_ReleasesTheUnwoundFrames()
    {
        // The abort fires inside the child frame, so the interpreter has to release the frames it unwound
        // past or their pooled data stacks stay rooted for the lifetime of the reused machine.
        DeployContract(TestItem.AddressC, Prepare.EvmCode
            .Op(Instruction.JUMPDEST)
            .PushData(0).Op(Instruction.SLOAD).Op(Instruction.POP)
            .PushData(0).Op(Instruction.JUMP).Done);
        Transaction tx = SponsoredTx(Prepare.EvmCode.StaticCall(TestItem.AddressC, 50_000).Op(Instruction.POP).Done);
        FrameTxValidationTracer tracer = Tracer(tx);

        Assert.Throws<OperationCanceledException>(() => Run(tx, tracer));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.True);
            // The release-mode tripwire: the interpreter's own Debug.Assert is compiled out of every CI job.
            Assert.That(StateStack().Count, Is.Zero);
        }
    }

    /// <summary>The interpreter's call-frame stack, which only a clean unwind leaves empty.</summary>
    private VmStateStack<EthereumGasPolicy> StateStack() =>
        (VmStateStack<EthereumGasPolicy>)typeof(VirtualMachine<EthereumGasPolicy>)
            .GetField("_stateStack", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(_virtualMachine)!;

    [Test]
    public void Simulate_DeployFrameAfterANonExpiryVerifyFrame_NotClaimedAsTheDeployGap()
    {
        // RecognizedPrefixLength reaches index 1 only past an expiry-verify frame, so a deploy frame
        // behind any other frame is not the shape the decline describes.
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressC, gasLimit: 200_000, UInt256.Zero, default),
            SelfVerifyFrame());

        (TransactionResult result, _) = Simulate(tx);

        Assert.That(result.ErrorDescription, Does.Not.Contain("deploy frame"));
    }

    /// <summary>Runs a prefix the tracer may abort mid-execution, returning the tracer either way.</summary>
    private (TransactionResult, FrameTxValidationTracer) SimulateAllowingAbort(Transaction tx, ulong? slotNumber = null, int maxCodeDependencies = int.MaxValue, Address? beneficiary = null)
    {
        FrameTxValidationTracer tracer = Tracer(tx, maxCodeDependencies: maxCodeDependencies);
        try
        {
            return (Run(tx, tracer, slotNumber, beneficiary: beneficiary), tracer);
        }
        catch (OperationCanceledException)
        {
            return (default, tracer);
        }
    }

    [TestCase(0, true, TestName = "a payer covering max_fee resolves")]
    [TestCase(-1, false, TestName = "a payer one wei short of max_fee does not")]
    public void Simulate_PricesTheApproveGateAtTheMaxFee(int balanceDelta, bool resolves)
    {
        // The base fees at inclusion are unknown here, so the simulated APPROVE gate prices max_cost at its bound,
        // max_fee, as the admission exposure gate does.
        const ulong maxFee = 1_000_000;
        Transaction tx = FrameTx(nonce: 0, new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 30_000, UInt256.Zero, default));
        tx.MaxFee = maxFee;

        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), (UInt256)(maxFee + (ulong)(long)balanceDelta));

        (_, FrameTxValidationTracer tracer) = Simulate(tx);

        Assert.That(tracer.Payer, resolves ? Is.EqualTo(Sender) : Is.Null);
    }

    [Test]
    public void Simulate_UnpaidPrefixFollowedByAnExecutionFrame_RejectedAsNeverSettingAPayer()
    {
        // A scope-less DEFAULT frame is also the ordinary execution frame, so the deploy decline must
        // not claim this permanently-invalid shape.
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecution), 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Default, FrameFlags.None, TestItem.AddressC, gasLimit: 200_000, UInt256.Zero, default));

        (TransactionResult result, _) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("never set a payer"));
        }
    }

    [Test]
    public void Simulate_PrefixLedByAProofThatDoesNotHold_RejectedAsAnInvalidClaim()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0, MismatchedSignerProof(), SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
            Assert.That(tracer.Payer, Is.Null);
        }
    }

    [Test]
    public void Simulate_CallerAssertsProofsPreVerified_SkipsTheProtocolVerifierProofAndResolvesThePayer()
    {
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0, MismatchedSignerProof(), SelfVerifyFrame());

        (TransactionResult result, FrameTxValidationTracer tracer) = Simulate(tx, extraOptions: ExecutionOptions.FrameProofsPreVerified);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(Sender));
        }
    }

    /// <summary>The pool evaluates only protocol verifier claims directly, so a contract verifier's proof frame still runs
    /// under <see cref="ExecutionOptions.FrameProofsPreVerified"/>.</summary>
    [Test]
    public void Simulate_ContractVerifierProof_RunsWhetherOrNotProofsArePreVerified([Values] bool preVerified, [Values] bool holds)
    {
        Address verifier = TestItem.AddressC;
        DeployContract(verifier, holds ? Prepare.EvmCode.Op(Instruction.STOP).Done : Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0,
            FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], gasLimit: 10_000),
            SelfVerifyFrame());

        (TransactionResult result, _) = Simulate(tx, extraOptions: preVerified ? ExecutionOptions.FrameProofsPreVerified : ExecutionOptions.None);

        Assert.That(result.TransactionExecuted, Is.EqualTo(holds), result.ErrorDescription);
        if (!holds) Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
    }

    /// <summary>A proof frame's whole execution limit counts against <c>MAX_VERIFY_GAS</c>, whether it runs or the pool
    /// already evaluated it.</summary>
    [Test]
    public void Simulate_ProofFrameLimit_CountsAgainstMaxVerifyGas([Values] bool preVerified, [Values] bool fits)
    {
        const ulong maxVerifyGas = 100_000;
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        // Too little is left behind the larger limit for the VERIFY frame to approve.
        ulong proofLimit = fits ? FrameTxTestFrames.Secp256k1ProofGas : maxVerifyGas - 10;
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Secp256k1Proof(Sender, proofLimit),
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 50_000, UInt256.Zero, default));
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA);
        FrameTxValidationTracer tracer = new(tx.SenderAddress!, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec, maxVerifyGas: maxVerifyGas);

        TransactionResult result = Run(tx, tracer, extraOptions: preVerified ? ExecutionOptions.FrameProofsPreVerified : ExecutionOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.EqualTo(fits), result.ErrorDescription);
            Assert.That(tracer.Payer, Is.EqualTo(fits ? Sender : null));
            if (!fits) Assert.That(result.ErrorDescription, Does.Contain("MAX_VERIFY_GAS"));
        }
    }

    [Test]
    public void Process_MainPathWithProofsPreVerified_VerifiesTheProofsAnyway()
    {
        // The assertion is only legible to the prefix simulation, so a caller that sets it on any other
        // path — block execution, eth_call, eth_estimateGas, eth_simulate, debug_traceCall — gains nothing.
        DeployContract(Sender, ApproveCode(FrameFlags.ApproveExecutionAndPayment), 1.Ether);
        Transaction tx = FrameTx(nonce: 0, MismatchedSignerProof(), SelfVerifyFrame());
        Block block = Build.A.Block.WithNumber(1).WithBaseFeePerGas(0).WithTransactions(tx).WithGasLimit(30_000_000).TestObject;
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));

        TransactionResult result = _transactionProcessor.Process(tx, NullTxTracer.Instance, ExecutionOptions.FrameProofsPreVerified);

        Assert.That(result.ErrorDescription, Is.EqualTo(FrameTxValidation.ProofClaimDoesNotHold));
    }

    /// <summary>A canonical secp256k1 proof over the canonical signature hash that recovers to an address other than its key.</summary>
    /// <remarks><c>1^3 + 7</c> is a quadratic residue, so <c>r = 1</c> recovers rather than failing verification.</remarks>
    private static TxFrame MismatchedSignerProof()
    {
        byte[] raw = new byte[Eip8141Constants.Secp256k1ProofLength];
        raw[32] = 1; // r = 1
        raw[64] = 1; // s = 1
        return FrameTxTestFrames.Proof(Eip8141Constants.Secp256k1VerifierAddress, TestItem.AddressB.Bytes, default, raw, FrameTxTestFrames.Secp256k1ProofGas);
    }

    private static TestCaseData ParityCase(string name, byte param, bool approveWhenZero, bool expectedValid) =>
        new TestCaseData(param, approveWhenZero, expectedValid).SetName($"Parity_{name}");

    /// <summary>
    /// Asserts that the pool's validation-prefix simulation reaches the same verdict on
    /// <paramref name="tx"/> as full execution does.
    /// </summary>
    /// <remarks>Simulation runs first because it rolls its state back; execution then runs against the
    /// state the pool judged. A divergence either admits a transaction execution rejects, or drops one
    /// it would have accepted.</remarks>
    private void AssertPrefixVerdictParity(Transaction tx, bool expectedValid, string? expectedViolation = null)
    {
        (TransactionResult simulated, FrameTxValidationTracer tracer) = Simulate(tx);
        TransactionResult executed = Execute(tx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.EqualTo(expectedViolation is not null), tracer.ViolationReason);
            Assert.That(tracer.ViolationReason, Is.EqualTo(expectedViolation));
            Assert.That(executed.TransactionExecuted, Is.EqualTo(expectedValid), executed.ErrorDescription);
            Assert.That(simulated.TransactionExecuted, Is.EqualTo(executed.TransactionExecuted),
                $"simulation said '{simulated.ErrorDescription ?? "valid"}', execution said '{executed.ErrorDescription ?? "valid"}'");
        }
    }

    /// <summary>Code approving <paramref name="scope"/> only when <c>FRAMEPARAM</c> field
    /// <paramref name="param"/> of frame 0 reads as zero, or only when it does not.</summary>
    /// <remarks>An approval the context refuses reverts the frame, so a scope of zero is the rejection.</remarks>
    private static byte[] ApprovesOnFrameReading(byte param, bool approveWhenZero, FrameFlags scope)
    {
        Prepare code = Prepare.EvmCode.PushData(param).PushData(0).Op(Instruction.FRAMEPARAM).Op(Instruction.ISZERO);
        if (!approveWhenZero) code = code.Op(Instruction.ISZERO);
        // APPROVE stack order (top to bottom): offset, length, scope.
        return code.PushData((byte)scope).Op(Instruction.MUL).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;
    }

    private TransactionResult Execute(Transaction tx, Address? beneficiary = null)
    {
        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(beneficiary ?? Beneficiary)
            .WithTransactions(tx)
            .WithGasLimit(30_000_000).TestObject;
        return _transactionProcessor.Execute(tx, new BlockExecutionContext(block.Header, Spec), NullTxTracer.Instance);
    }

    private (TransactionResult, FrameTxValidationTracer) Simulate(Transaction tx, ulong? slotNumber = null, ExecutionOptions extraOptions = ExecutionOptions.None)
    {
        FrameTxValidationTracer tracer = Tracer(tx);
        return (Run(tx, tracer, slotNumber, extraOptions), tracer);
    }

    private FrameTxValidationTracer Tracer(Transaction tx, TimeSpan timeout = default, TimeProvider? time = null, int maxCodeDependencies = int.MaxValue) =>
        new(tx.SenderAddress!, Eip8141Constants.ExpiryVerifierAddress, _stateProvider, Spec, timeout, time, maxCodeDependencies: maxCodeDependencies);

    private TransactionResult Run(Transaction tx, FrameTxValidationTracer tracer, ulong? slotNumber = null, ExecutionOptions extraOptions = ExecutionOptions.None, Address? beneficiary = null)
    {
        Block block = Build.A.Block.WithNumber(1)
            .WithBaseFeePerGas(0)
            .WithBeneficiary(beneficiary ?? Beneficiary)
            .WithTransactions(tx)
            .WithSlotNumber(slotNumber)
            .WithGasLimit(30_000_000).TestObject;
        _transactionProcessor.SetBlockExecutionContext(new BlockExecutionContext(block.Header, Spec));
        return _transactionProcessor.Process(tx, tracer, ExecutionOptions.FrameValidationPrefixOnly | extraOptions);
    }

    private void DeployContract(Address address, byte[] code, UInt256 balance = default)
    {
        _stateProvider.CreateAccount(address, balance);
        _stateProvider.InsertCode(address, code, Spec);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
    }

    private void FundAccount(Address address, UInt256 balance)
    {
        _stateProvider.CreateAccount(address, balance);
        _stateProvider.Commit(Spec);
        _stateProvider.CommitTree(0);
    }

    /// <summary>Installs the EIP-7997 factory and returns the address it deploys <paramref name="initCode"/> to.</summary>
    private Address InstallFactory(byte[] initCode)
    {
        DeployContract(Factory, Eip8141Constants.Eip7997FactoryCode);
        return ContractAddress.From(Factory, Salt, initCode);
    }

    /// <summary>A <c>deploy | self_verify</c> prefix whose sender is the account the factory deploys <paramref name="initCode"/> to.</summary>
    private static Transaction DeployTx(byte[] initCode, ulong deployFrameGas = 200_000)
    {
        Transaction tx = FrameTx(nonce: 0, DeployFrame(initCode, executionGasLimit: deployFrameGas), SelfVerifyFrame());
        tx.SenderAddress = ContractAddress.From(Factory, Salt, initCode);
        return tx;
    }

    private static TxFrame ExpiryVerifyFrame()
    {
        byte[] data = new byte[Eip8141Constants.ExpiryDataLength];
        BinaryPrimitives.WriteUInt64BigEndian(data, ulong.MaxValue);
        return new TxFrame(FrameMode.Verify, FrameFlags.None, Eip8141Constants.ExpiryVerifierAddress,
            gasLimit: 50_000, UInt256.Zero, data);
    }

    // A deploy frame is the one prefix frame that writes state, so it needs a limits.state budget.
    private static TxFrame DeployFrame(byte[] initCode, ulong stateGasLimit = 200_000, ulong executionGasLimit = 200_000) =>
        new(FrameMode.Default, FrameFlags.None, Factory, executionGasLimit, stateGasLimit, UInt256.Zero, Salt.Concat(initCode).ToArray());

    private static byte[] ApproveCode(FrameFlags scope) =>
        Prepare.EvmCode.PushData((byte)scope).PushData(0).PushData(0).Op(Instruction.APPROVE).Done;

    private static TxFrame SelfVerifyFrame() =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, default);

    /// <summary>Deploys <paramref name="code"/> followed by a payment approval at <see cref="Sponsor"/>, and returns a prefix in which
    /// tx.sender approves execution and the sponsor's pay frame runs that code, followed by <paramref name="body"/>.</summary>
    /// <remarks>The paymaster frame, unlike the sender's VERIFY frame, may call existing contracts, so it carries the call target rules.</remarks>
    private Transaction SponsoredTx(byte[] code, params TxFrame[] body) => SponsoredTx(code, [], body);

    private Transaction SponsoredTx(byte[] code, byte[] senderPrologue, params TxFrame[] body)
    {
        DeployContract(Sender, [.. senderPrologue, .. ApproveCode(FrameFlags.ApproveExecution)], 1.Ether);
        DeployContract(Sponsor, [.. code, .. ApproveCode(FrameFlags.ApprovePayment)], 1.Ether);
        return FrameTx(nonce: 0,
        [
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null, gasLimit: 200_000, UInt256.Zero, default),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, Sponsor, gasLimit: 200_000, UInt256.Zero, default),
            .. body,
        ]);
    }

    /// <summary>A clock that stands still until <see cref="StartTicking"/>, then advances one tick per
    /// reading, so elapsed time is a function of the interpreter's cancellation polling rather than of
    /// anything the test does before the run.</summary>
    private sealed class PollTickingTimeProvider : TimeProvider
    {
        private long _ticks;
        private bool _ticking;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticking ? _ticks++ : _ticks;

        public void StartTicking() => _ticking = true;
    }

    private static Transaction FrameTx(ulong nonce, params TxFrame[] frames) =>
        new()
        {
            Type = TxType.FrameTx,
            ChainId = TestBlockchainIds.ChainId,
            Nonce = nonce,
            SenderAddress = Sender,
            Frames = frames,
            GasPrice = 1,
            MaxFee = 1.Ether,
        };

    private static readonly Address BeneficiaryDelegate = new("0x000000000000000000000000000000000000c0d1");
    private static readonly Address BeneficiaryCallee = new("0x000000000000000000000000000000000000b0d1");

    private static byte[] ApprovesOnlyIfAStaticCallWithAllGasFails(Address target, int inputLength)
    {
        Prepare call = Prepare.EvmCode.PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0)
            .PushData(0).PushData(0).PushData(inputLength).PushData(0).PushData(target).Op(Instruction.GAS).Op(Instruction.STATICCALL);
        int skipApproval = call.Done.Length + 4;
        return call.PushData(skipApproval).Op(Instruction.JUMPI).Op(Instruction.APPROVE).Op(Instruction.JUMPDEST).Done;
    }

    private static Transaction SelfVerifyTx(ulong verifyGas) =>
        FrameTx(nonce: 0, new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, verifyGas, UInt256.Zero, default));

    private (FrameTxValidationTracer Tracer, bool ExecutesWithTheAccountAsBeneficiary, bool ExecutesUnderAnotherBeneficiary) SimulateAndExecuteWithBeneficiary(Transaction tx, Address beneficiary)
    {
        FrameTxValidationTracer tracer = Tracer(tx);
        try
        {
            RunWith(tx, tracer, beneficiary);
        }
        catch (OperationCanceledException)
        {
        }

        return (tracer, ExecuteWith(tx, beneficiary).TransactionExecuted, ExecuteWith(tx, Beneficiary).TransactionExecuted);
    }

    [TestCase(0x02, 19_000UL)]
    [TestCase(0x04, 10_000UL)]
    public void Simulate_DelegatedSenderApprovesOnlyIfAPrecompileRunsOutOfGasWithTheDelegateCold_IsRejected(byte precompile, ulong verifyGas)
    {
        UseWalletSpec();
        DeployContract(BeneficiaryDelegate, ApprovesOnlyIfAStaticCallWithAllGasFails(Address.FromNumber(precompile), 32 * 1024));
        DeployContract(Sender, [.. Eip7702Constants.DelegationHeader, .. BeneficiaryDelegate.Bytes], 1.Ether);

        (FrameTxValidationTracer tracer, bool executesInThatBlock, bool executesElsewhere) = SimulateAndExecuteWithBeneficiary(SelfVerifyTx(verifyGas), BeneficiaryDelegate);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.Violated, Is.True);
            Assert.That(tracer.ViolationReason, Is.EqualTo(OutOfGasHalt));
            Assert.That(tracer.MadeKeystoreCall, Is.False);
            Assert.That(tracer.Payer, Is.Null);
            Assert.That(executesInThatBlock, Is.False, "with the delegate warm as the beneficiary, the precompile call succeeds and the frame does not approve");
            Assert.That(executesElsewhere, Is.True, "under another beneficiary the delegate is cold and the frame approves");
        }
    }

    [Test]
    public void Simulate_VerifyFrameCallingAnImmutableContractThatIsTheBeneficiaryAndHandlingItsOutOfGas_IsRefusedThoughValidInAnotherProposersBlock()
    {
        UseWalletSpec();
        DeployContract(BeneficiaryCallee, Prepare.EvmCode.PushData(0x4000).Op(Instruction.MLOAD).Op(Instruction.POP).Op(Instruction.STOP).Done);
        DeployContract(Sender, ApprovesOnlyIfAStaticCallWithAllGasFails(BeneficiaryCallee, 0), 1.Ether);

        (FrameTxValidationTracer tracer, bool executesInThatBlock, bool executesElsewhere) = SimulateAndExecuteWithBeneficiary(SelfVerifyTx(4_500), BeneficiaryCallee);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracer.ViolationReason, Is.EqualTo($"STATICCALL in the VERIFY frame of tx.sender to {BeneficiaryCallee}, which is not a precompile permitted in the pure context"));
            Assert.That(tracer.Payer, Is.Null);
            Assert.That(executesInThatBlock, Is.False, "with the callee warm as the beneficiary, the call succeeds and the frame does not approve");
            Assert.That(executesElsewhere, Is.True, "under another beneficiary the callee is cold and the frame approves");
        }
    }
}
