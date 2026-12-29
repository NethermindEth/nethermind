// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Evm.Test;

/// <summary>The leanPCS draft's proof frame. No test here covers whether a statement is true: nothing in the client checks it.</summary>
public partial class FrameTxProcessorTests
{
    private const ulong LeanPcsEntryGas = Eip8038Constants.WarmAccess + Eip8038Constants.ColdAccountAccess;
    private static readonly Address Piop = TestItem.AddressD;
    private static readonly byte[] Transcript = [0xde, 0xad, 0xbe, 0xef];

    /// <summary>The PIOP contract gets the resolved claim and the transcript, without the statement.</summary>
    [Test]
    public void Execute_LeanPcs_PassesTheResolvedClaimAndTheTranscript(
        [Values(12, 32, 40)] int piopKeyLength, [Values(32, 33, 40, 64)] int msgLength, [Values] bool emptyTranscript)
    {
        DeployLeanPcs(HashingPiop());
        byte[] transcript = emptyTranscript ? [] : Transcript;
        Transaction tx = LeanPcsTx(new byte[40], transcript, piopKeyLength, new byte[msgLength]);
        byte[] claim = tx.Frames![0].GetClaim().ToArray();
        // The signature hash leaves the proof out, so the statement can be filled in afterwards.
        if (msgLength is 32 or 40) FrameTxSigHash.Compute(tx, claim.AsSpan(claim.Length - msgLength));

        TransactionResult result = Process(LeanPcsTx(HashStatement([.. claim, .. transcript]), transcript, piopKeyLength, new byte[msgLength]));

        Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
    }

    [TestCase(40, -1, true, TestName = "Execute_LeanPcs_ReturnedStatement_Holds")]
    [TestCase(40, 0, false, TestName = "Execute_LeanPcs_WrongFirstStatementByte_DoesNotHold")]
    [TestCase(40, 39, false, TestName = "Execute_LeanPcs_WrongLastStatementByte_DoesNotHold")]
    [TestCase(0, -1, false, TestName = "Execute_LeanPcs_NoReturnData_DoesNotHold")]
    [TestCase(39, -1, false, TestName = "Execute_LeanPcs_ShortReturnData_DoesNotHold")]
    [TestCase(41, -1, false, TestName = "Execute_LeanPcs_LongReturnData_DoesNotHold")]
    [TestCase(64, -1, false, TestName = "Execute_LeanPcs_AbiPaddedReturnData_DoesNotHold")]
    public void Execute_LeanPcs_RequiresExactlyTheStatement(int returnLength, int tamperedByte, bool holds)
    {
        DeployLeanPcs(HashingPiop(returnLength));
        byte[] claim = LeanPcsTx(new byte[40], Transcript).Frames![0].GetClaim().ToArray();
        byte[] statement = HashStatement([.. claim, .. Transcript]);
        if (tamperedByte >= 0) statement[tamperedByte] ^= 1;

        AssertLeanPcs(Process(LeanPcsTx(statement, Transcript)), holds);
    }

    /// <summary>EIP-8563 does not admit its opcode in the pure context, so it halts there unless leanPCS is on.</summary>
    [Test]
    public void Execute_ContractVerifier_KeccakF1600_RunsOnlyWithLeanPcs([Values] bool leanPcs)
    {
        _spec.IsEip8563Enabled = true;
        _spec.IsLeanPcsEnabled = leanPcs;
        Address verifier = TestItem.AddressD;
        DeployContract(verifier, Prepare.EvmCode.PushData(0).Op(Instruction.KECCAKF1600).Op(Instruction.STOP).Done);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        Transaction tx = FrameTx(nonce: 0, FrameTxTestFrames.Proof(verifier, Sender.Bytes, TestItem.KeccakA.Bytes, [1], 100_000), SelfVerifyFrame());

        AssertLeanPcs(Process(tx), holds: leanPcs);
    }

    [TestCaseSource(nameof(FailingPiops))]
    public void Execute_LeanPcs_PiopThatCannotRun_DoesNotHold(Address piop, byte[]? code)
    {
        _spec.IsLeanPcsEnabled = true;
        DeployContract(Recipient, ZeroStatementPiop);
        if (code is not null) DeployContract(piop, code);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        AssertLeanPcs(Process(LeanPcsTx(new byte[40], Transcript, piop: piop)), holds: false);
    }

    /// <summary>No proof can make a reserved address a PIOP, so a simulation does not take such a claim as holding.</summary>
    [Test]
    public void Simulate_LeanPcs_ReservedPiop_DoesNotHold([ValueSource(nameof(ReservedPiops))] Address piop, [Values(0, 40)] int proofLength)
    {
        DeployLeanPcs(ZeroStatementPiop);

        AssertLeanPcs(CallAndRestore(LeanPcsTx(new byte[proofLength], [], piop: piop)), holds: false);
    }

    private static readonly Address[] ReservedPiops =
        [IdentityPrecompile.Address, Eip8141Constants.Secp256k1VerifierAddress, LeanPcsConstants.VerifierAddress];

    private static IEnumerable<TestCaseData> FailingPiops()
    {
        yield return new TestCaseData(Piop, null).SetName("Execute_LeanPcs_CodelessPiop_DoesNotHold");
        yield return new TestCaseData(Piop, (byte[])[.. Eip7702Constants.DelegationHeader, .. Recipient.Bytes]).SetName("Execute_LeanPcs_DelegatedPiop_DoesNotHold");
        yield return new TestCaseData(Piop, Prepare.EvmCode.PushData(40).PushData(0).Op(Instruction.REVERT).Done).SetName("Execute_LeanPcs_RevertingPiop_DoesNotHold");
        yield return new TestCaseData(Piop, (byte[])[(byte)Instruction.CALLER, .. ZeroStatementPiop]).SetName("Execute_LeanPcs_ImpurePiop_DoesNotHold");
        foreach (Address reserved in ReservedPiops)
        {
            yield return new TestCaseData(reserved, null).SetName($"Execute_LeanPcs_ReservedPiop_{reserved}_DoesNotHold");
        }
    }

    /// <summary>The frame pays the verifier's warm access, the PIOP contract's cold access and the PIOP's execution; one unit
    /// less at either step fails it.</summary>
    [TestCase(LeanPcsEntryGas + 12, true)]
    [TestCase(LeanPcsEntryGas + 11, false)]
    [TestCase(LeanPcsEntryGas - 1, false)]
    [TestCase(Eip8038Constants.WarmAccess - 1, false)]
    public void Execute_LeanPcs_GasBoundary(ulong gasLimit, bool holds)
    {
        DeployLeanPcs(ZeroStatementPiop);

        AssertLeanPcs(Process(LeanPcsTx(new byte[40], Transcript, gasLimit: gasLimit)), holds);
    }

    [TestCase(31, 40, TestName = "Execute_LeanPcs_KeyOf51Bytes_DoesNotHold")]
    [TestCase(13, 40, TestName = "Execute_LeanPcs_KeyOf33Bytes_DoesNotHold")]
    [TestCase(44, 40, TestName = "Execute_LeanPcs_KeyOf64Bytes_DoesNotHold")]
    [TestCase(12, 39, TestName = "Execute_LeanPcs_TruncatedStatement_DoesNotHold")]
    public void Execute_LeanPcs_MalformedFrame_IsRejected(int piopKeyLength, int proofLength)
    {
        DeployLeanPcs(ZeroStatementPiop);

        Assert.That(Process(LeanPcsTx(new byte[proofLength], [], piopKeyLength)).TransactionExecuted, Is.False);
    }

    /// <summary>A simulation takes a claim with no proof yet as holding, but not one whose key no proof can satisfy.</summary>
    [TestCase(12, 0, true, TestName = "Simulate_LeanPcs_MissingProof_ClaimTakenAsHolding")]
    [TestCase(12, 39, true, TestName = "Simulate_LeanPcs_TruncatedStatement_ClaimTakenAsHolding")]
    [TestCase(31, 0, false, TestName = "Simulate_LeanPcs_KeyOf51Bytes_ClaimDoesNotHold")]
    [TestCase(13, 0, false, TestName = "Simulate_LeanPcs_KeyOf33Bytes_ClaimDoesNotHold")]
    [TestCase(13, 40, false, TestName = "Simulate_LeanPcs_KeyOf33BytesWithProof_ClaimDoesNotHold")]
    [TestCase(44, 40, false, TestName = "Simulate_LeanPcs_KeyOf64BytesWithProof_ClaimDoesNotHold")]
    public void Simulate_LeanPcs_MalformedClaimDoesNotHold(int piopKeyLength, int proofLength, bool executes)
    {
        DeployLeanPcs(ZeroStatementPiop);

        TransactionResult result = CallAndRestore(LeanPcsTx(new byte[proofLength], [], piopKeyLength));

        Assert.That(result.TransactionExecuted, Is.EqualTo(executes), result.ErrorDescription);
    }

    /// <summary>A simulation excuses a missing statement only in a frame that can pay both entry charges, so a gas search
    /// never settles below them.</summary>
    [Test]
    public void Simulate_LeanPcs_MissingStatement_HasToAffordTheEntryCharges(
        [Values(0, 39)] int proofLength, [Values(Eip8038Constants.WarmAccess, LeanPcsEntryGas - 1, LeanPcsEntryGas)] ulong gasLimit)
    {
        DeployLeanPcs(ZeroStatementPiop);

        TransactionResult result = CallAndRestore(LeanPcsTx(new byte[proofLength], [], gasLimit: gasLimit));

        Assert.That(result.TransactionExecuted, Is.EqualTo(gasLimit >= LeanPcsEntryGas), result.ErrorDescription);
    }

    /// <summary>With the flag off the address is an ordinary codeless account, so its proof frame fails.</summary>
    [Test]
    public void Execute_LeanPcs_FlagOff_DoesNotHold()
    {
        DeployLeanPcs(ZeroStatementPiop);
        _spec.IsLeanPcsEnabled = false;

        AssertLeanPcs(Process(LeanPcsTx(new byte[40], Transcript)), holds: false);
    }

    /// <summary>A message call to the verifier fails while the flag is on, and reaches an ordinary account while it is off.</summary>
    [Test]
    public void Execute_CallToLeanPcsVerifier_Halts([Values] bool enabled)
    {
        _spec.IsLeanPcsEnabled = enabled;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0)
            .PushData(LeanPcsConstants.VerifierAddress).PushData(5_000).Op(Instruction.STATICCALL)
            .PushData(0).Op(Instruction.SSTORE).Op(Instruction.STOP).Done);

        TransactionResult result = Process(FrameTx(nonce: 0, SelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(StorageAt(new StorageCell(Observer, 0)), Is.EqualTo(enabled ? UInt256.Zero : UInt256.One));
        }
    }

    [Test]
    public void Execute_LeanPcs_RecordsThePiopButNotTheVerifierInTheBlockAccessList()
    {
        TracedAccessWorldState tracedState = new(_stateProvider, false);
        EthereumTransactionProcessor processor = BuildProcessor(tracedState, new EthereumCodeInfoRepository(tracedState));
        DeployLeanPcs(ZeroStatementPiop);
        BlockAccessListAtIndex bal = new();
        tracedState.SetGeneratingBlockAccessList(bal);

        TransactionResult result = Process(processor, LeanPcsTx(new byte[40], Transcript));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(bal.GetAccountChanges(Piop), Is.Not.Null);
            Assert.That(bal.GetAccountChanges(LeanPcsConstants.VerifierAddress), Is.Null);
        }
    }

    /// <summary>The leanPCS repository's membership contract on a proof its prover made, at the exact gas its own EVM measured.</summary>
    /// <param name="tamperedByte">Counted from the end of the frame's data; negative leaves it intact.</param>
    [TestCase(-1, 0UL, true, TestName = "Execute_LeanPcs_RealMembershipProof_Holds")]
    [TestCase(-1, 1UL, false, TestName = "Execute_LeanPcs_RealMembershipProof_OneGasShort_DoesNotHold")]
    [TestCase(0, 0UL, false, TestName = "Execute_LeanPcs_RealMembershipProof_TamperedTranscript_DoesNotHold")]
    [TestCase(247, 0UL, false, TestName = "Execute_LeanPcs_RealMembershipProof_TamperedStatement_DoesNotHold")]
    [TestCase(288, 0UL, false, TestName = "Execute_LeanPcs_RealMembershipProof_TamperedMsg_DoesNotHold")]
    public void Execute_LeanPcs_RealMembershipProof(int tamperedByte, ulong gasShortfall, bool holds)
    {
        _spec.IsEip8563Enabled = true;
        _spec.IsMulFieldEnabled = true;
        using Stream stream = typeof(FrameTxProcessorTests).Assembly.GetManifestResourceStream("LeanPcs.membership.json")!;
        using JsonDocument vector = JsonDocument.Parse(stream);
        JsonElement root = vector.RootElement;
        byte[] data = Bytes.FromHexString(root.GetProperty("frameData").GetString()!);
        if (tamperedByte >= 0) data[^(tamperedByte + 1)] ^= 1;
        _spec.IsLeanPcsEnabled = true;
        DeployContract(new Address(root.GetProperty("piop").GetString()!), Bytes.FromHexString(root.GetProperty("code").GetString()!));
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        ulong gasLimit = LeanPcsEntryGas + root.GetProperty("piopExecutionGas").GetUInt64() - gasShortfall;

        TransactionResult result = Process(FrameTx(nonce: 0,
            new TxFrame(FrameMode.Proof, FrameFlags.None, LeanPcsConstants.VerifierAddress, gasLimit, UInt256.Zero, data), SelfVerifyFrame()));

        AssertLeanPcs(result, holds);
    }

    private static void AssertLeanPcs(TransactionResult result, bool holds)
    {
        if (holds) Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
        else AssertProofClaimDoesNotHold(result);
    }

    private void DeployLeanPcs(byte[] piopCode)
    {
        _spec.IsLeanPcsEnabled = true;
        DeployContract(Piop, piopCode);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
    }

    private static Transaction LeanPcsTx(byte[] statement, byte[] transcript, int piopKeyLength = 12, byte[]? msg = null,
        Address? piop = null, ulong gasLimit = 50_000) =>
        FrameTx(nonce: 0,
            FrameTxTestFrames.Proof(LeanPcsConstants.VerifierAddress, [.. (piop ?? Piop).Bytes, .. new byte[piopKeyLength]],
                msg ?? TestItem.KeccakA.BytesToArray(), [.. statement, .. transcript], gasLimit),
            SelfVerifyFrame());

    /// <summary>Returns 40 zero bytes for 12 gas.</summary>
    private static readonly byte[] ZeroStatementPiop = Prepare.EvmCode.PushData(40).PushData(0).Op(Instruction.RETURN).Done;

    /// <summary>Returns the first bytes of <c>keccak256(calldata)</c> followed by zeros, so its result pins the whole calldata.</summary>
    private static byte[] HashingPiop(int returnLength = LeanPcsConstants.StatementLength) => Prepare.EvmCode
        .Op(Instruction.CALLDATASIZE).PushData(0).PushData(0).Op(Instruction.CALLDATACOPY)
        .Op(Instruction.CALLDATASIZE).PushData(0).Op(Instruction.KECCAK256)
        .PushData(1024).Op(Instruction.MSTORE)
        .PushData(returnLength).PushData(1024).Op(Instruction.RETURN).Done;

    private static byte[] HashStatement(byte[] calldata) => [.. Keccak.Compute(calldata).Bytes, .. new byte[8]];
}
