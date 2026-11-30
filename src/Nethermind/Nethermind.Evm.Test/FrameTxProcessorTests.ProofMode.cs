// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Call;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.Prestate;
using Nethermind.Blockchain.Tracing.GethStyle.Custom.Native.StateGas;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Blockchain.Tracing;
using Nethermind.Blockchain;
using Nethermind.Consensus.Tracing;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Precompiles;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test;
using Nethermind.Core;
using Nethermind.Crypto;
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
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Specs;
using Nethermind.State.OverridableEnv;

namespace Nethermind.Evm.Test;

public partial class FrameTxProcessorTests
{
    private const Instruction ProofParam = Instruction.SIGPARAM;
    private const ulong ProofFrameGasLimit = 50_000;
    private static readonly EthereumEcdsa ProofEcdsa = new(TestBlockchainIds.ChainId);

    private void UseProofMode()
    {
        _spec = new OverridableReleaseSpec(Eip8141ProofPrototype.Instance) { IsEip8250Enabled = true, IsEip8272Enabled = true, IsEip7906Enabled = true };
        _specProvider = new TestSpecProvider(_spec);
        _transactionProcessor = BuildProcessor(_stateProvider, new EthereumCodeInfoRepository(_stateProvider));
    }

    private static byte[] PaddedKey(Address address)
    {
        byte[] key = new byte[32];
        address.Bytes.CopyTo(key.AsSpan(12));
        return key;
    }

    private static TxFrame ProofFrame(Address verifier, byte[] key, byte[] msg, byte[] proof, ulong gasLimit = ProofFrameGasLimit, FrameFlags flags = FrameFlags.None) =>
        new(FrameMode.Proof, flags, verifier, gasLimit, UInt256.Zero, Bytes.Concat(key, msg, proof));

    private static TxFrame ProofSelfVerifyFrame(params byte[] proofIndex) =>
        new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, proofIndex.Length == 0 ? [0] : proofIndex);

    private static TxFrame Secp256k1ProofFrame() =>
        ProofFrame(PrecompiledAddresses.Secp256k1Verifier, PaddedKey(Sender), new byte[32], new byte[65]);

    private static Transaction ProofTx(params TxFrame[] frames)
    {
        Transaction tx = FrameTx(nonce: 0, frames);
        tx.FrameSignatures = null;
        return tx;
    }

    private static void SignSecp256k1Proof(Transaction tx, int frameIndex, PrivateKey key)
    {
        ValueHash256 sigHash = FrameTxSigHash.ComputeValue(tx);
        Signature signature = ProofEcdsa.Sign(key, in sigHash);
        Span<byte> proof = MemoryMarshal.AsMemory(tx.Frames![frameIndex].Data).Span[64..];
        proof[0] = signature.RecoveryId;
        signature.Bytes.CopyTo(proof[1..]);
    }

    private void DeployObserverReadingProofParam(byte param) =>
        DeployContract(Observer, Prepare.EvmCode
            .PushData(param).PushData(0).Op(ProofParam)
            .PushData(0).Op(Instruction.SSTORE).Done);

    [Test]
    public void ProofMode_DefaultCodeSender_ApprovesWithSecp256k1Claim()
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        Transaction tx = ProofTx(Secp256k1ProofFrame(), ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        Assert.That(Process(tx).TransactionExecuted, Is.True);
    }

    [Test]
    public void ProofMode_PrecompileVerifier_RecordsTheVerifierInTheBal()
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        (EthereumTransactionProcessor tracedProcessor, TracedAccessWorldState tracedState) = TracedProcessor();
        Transaction tx = ProofTx(Secp256k1ProofFrame(), ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        bool executed = Process(tracedProcessor, tx).TransactionExecuted;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed, Is.True);
            Assert.That(tracedState.GetGeneratingBlockAccessList()!.GetAccountChanges(PrecompiledAddresses.Secp256k1Verifier), Is.Not.Null);
        }
    }

    [Test]
    public void ProofMode_ProofFrameOverVerifyGasBudget_RejectedBeforeVerifying()
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        TxFrame proof = ProofFrame(PrecompiledAddresses.Secp256k1Verifier, PaddedKey(Sender), new byte[32], new byte[65], gasLimit: Eip8141Constants.MaxVerifyGas + 1);
        Transaction tx = ProofTx(proof, ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        Assert.That(Process(tx).ErrorDescription, Does.Contain("MAX_VERIFY_GAS"));
    }

    [Test]
    public void ProofMode_SigHashIgnoresProofBytes()
    {
        Transaction tx = ProofTx(Secp256k1ProofFrame(), ProofSelfVerifyFrame());
        ValueHash256 before = FrameTxSigHash.ComputeValue(tx);
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        Assert.That(FrameTxSigHash.ComputeValue(tx), Is.EqualTo(before));
    }

    private static Transaction CommitProofTx(FrameFlags flags)
    {
        TxFrame proofFrame = ProofFrame(PrecompiledAddresses.Secp256k1Verifier, PaddedKey(Sender), Keccak.Compute("msg").Bytes.ToArray(), new byte[65], flags: flags);
        return ProofTx(proofFrame, ProofSelfVerifyFrame());
    }

    private static ValueHash256 SigHashAfterFlippingLastProofByte(Transaction tx)
    {
        MemoryMarshal.AsMemory(tx.Frames![0].Data).Span[^1] ^= 1;
        return FrameTxSigHash.ComputeValue(tx);
    }

    [Test]
    public void ProofMode_SigHashCommitsToProofOfCommittedFrame()
    {
        Transaction tx = CommitProofTx(FrameFlags.ProofCommit);
        ValueHash256 before = FrameTxSigHash.ComputeValue(tx);

        Assert.That(SigHashAfterFlippingLastProofByte(tx), Is.Not.EqualTo(before));
    }

    [Test]
    public void ProofMode_SigHashIgnoresProofOfFrameWithReadFlag()
    {
        Transaction tx = CommitProofTx(FrameFlags.ProofRead);
        ValueHash256 before = FrameTxSigHash.ComputeValue(tx);

        Assert.That(SigHashAfterFlippingLastProofByte(tx), Is.EqualTo(before));
    }

    [Test]
    public void ProofMode_WrongSigner_InvalidatesTransaction()
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        Transaction tx = ProofTx(Secp256k1ProofFrame(), ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyB);

        Assert.That(Process(tx).TransactionExecuted, Is.False);
    }

    [Test]
    public void ProofMode_DefaultCodeSender_RejectsClaimWithExplicitMsg()
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        ValueHash256 msg = Keccak.Compute("explicit message");
        Signature signature = ProofEcdsa.Sign(TestItem.PrivateKeyA, in msg);
        byte[] proof = [signature.RecoveryId, .. signature.Bytes];
        TxFrame proofFrame = ProofFrame(PrecompiledAddresses.Secp256k1Verifier, PaddedKey(Sender), msg.Bytes.ToArray(), proof);

        Assert.That(Process(ProofTx(proofFrame, ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient))).TransactionExecuted, Is.False);
    }

    [TestCase((byte)0x00)]
    [TestCase((byte)0x01)]
    [TestCase((byte)0x02)]
    public void ProofMode_ProofParam_ReturnsClaim(byte param)
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        DeployObserverReadingProofParam(param);
        Transaction tx = ProofTx(Secp256k1ProofFrame(), ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        bool executed = Process(tx).TransactionExecuted;
        byte[] expected = param switch
        {
            0x00 => PaddedKey(Sender),
            0x01 => PaddedKey(PrecompiledAddresses.Secp256k1Verifier),
            _ => new byte[32],
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed, Is.True);
            Assert.That(StorageAt(new StorageCell(Observer, 0)), Is.EqualTo(new UInt256(expected, isBigEndian: true)));
        }
    }

    [Test]
    public void ProofMode_ProofParamOnNonProofFrame_HaltsSenderFrame()
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0).PushData(1).Op(ProofParam)
            .PushData(0).Op(Instruction.SSTORE).Done);
        Transaction tx = ProofTx(Secp256k1ProofFrame(), ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        bool executed = Process(tx).TransactionExecuted;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed, Is.True);
            Assert.That(StorageAt(new StorageCell(Observer, 0)), Is.EqualTo(UInt256.Zero));
        }
    }

    [Test]
    public void ProofMode_FrameDataLoadOfProofFrame_HaltsSenderFrame()
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0).PushData(0).Op(Instruction.FRAMEDATALOAD)
            .PushData(0).Op(Instruction.SSTORE)
            .PushData(1).PushData(1).Op(Instruction.SSTORE).Done);
        Transaction tx = ProofTx(Secp256k1ProofFrame(), ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        bool executed = Process(tx).TransactionExecuted;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed, Is.True);
            Assert.That(StorageAt(new StorageCell(Observer, 1)), Is.EqualTo(UInt256.Zero));
        }
    }

    [TestCase((byte)0x04, 129UL, TestName = "ProofMode_FrameParamDataLengthOfProofFrame_ReturnsEncodedLength")]
    [TestCase((byte)0x02, (ulong)FrameMode.Proof, TestName = "ProofMode_FrameParamModeOfProofFrame_ReturnsProof")]
    public void ProofMode_FrameParamOfProofFrame(byte param, ulong expected)
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        DeployContract(Observer, Prepare.EvmCode
            .PushData(param).PushData(0).Op(Instruction.FRAMEPARAM)
            .PushData(0).Op(Instruction.SSTORE).Done);
        Transaction tx = ProofTx(Secp256k1ProofFrame(), ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Observer));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        bool executed = Process(tx).TransactionExecuted;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed, Is.True);
            Assert.That(StorageAt(new StorageCell(Observer, 0)), Is.EqualTo((UInt256)expected));
        }
    }

    private static byte[] VerifyReadingProofFrameCode(bool copy) =>
    [
        .. copy
            ? Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0).Op(Instruction.FRAMEDATACOPY).Done
            : Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.FRAMEDATALOAD).Op(Instruction.POP).Done,
        .. ApproveCode(FrameFlags.ApproveExecutionAndPayment),
    ];

    private static Transaction ProofFrameReaderTx(Address verifier, FrameFlags proofFlags)
    {
        TxFrame proofFrame = ContractProofTx(verifier).Frames![0];
        TxFrame flagged = new(FrameMode.Proof, proofFlags, proofFrame.Target, proofFrame.ExecutionGasLimit, UInt256.Zero, proofFrame.Data);
        return ProofTx(flagged, Frame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null));
    }

    [TestCase(FrameFlags.ProofRead, false, true)]
    [TestCase(FrameFlags.ProofRead, true, true)]
    [TestCase(FrameFlags.None, false, false)]
    [TestCase(FrameFlags.None, true, false)]
    public void ProofMode_VerifyFrameReadsProofFrameData_OnlyWithReadFlag(FrameFlags proofFlags, bool copy, bool executes)
    {
        UseProofMode();
        DeploySmartSender(VerifyReadingProofFrameCode(copy));
        DeployContract(Recipient, EchoProofVerifierCode());

        Assert.That(Process(ProofFrameReaderTx(Recipient, proofFlags)).TransactionExecuted, Is.EqualTo(executes));
    }

    [Test]
    public void ProofMode_ReadFlagDoesNotLetSenderFrameReadProofFrameData()
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, EchoProofVerifierCode());
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0).PushData(0).Op(Instruction.FRAMEDATALOAD)
            .PushData(0).Op(Instruction.SSTORE)
            .PushData(1).PushData(1).Op(Instruction.SSTORE).Done);
        Transaction proofTx = ProofFrameReaderTx(Recipient, FrameFlags.ProofRead);
        Transaction tx = ProofTx(proofTx.Frames![0], proofTx.Frames[1], Frame(FrameMode.Sender, target: Observer));

        bool executed = Process(tx).TransactionExecuted;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed, Is.True);
            Assert.That(StorageAt(new StorageCell(Observer, 1)), Is.EqualTo(UInt256.Zero));
        }
    }

    [TestCase(new byte[0])]
    [TestCase(new byte[] { 0, 0 })]
    [TestCase(new byte[] { 1 })]
    public void ProofMode_DefaultCodeSender_RejectsDataThatIsNotItsProofIndex(byte[] data)
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        TxFrame verify = new(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 200_000, UInt256.Zero, data);
        Transaction tx = ProofTx(Secp256k1ProofFrame(), verify, Frame(FrameMode.Sender, target: Recipient));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        Assert.That(Process(tx).TransactionExecuted, Is.False);
    }

    [Test]
    public void ProofMode_ContractVerifierReturningNothing_ClaimHolds()
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.Op(Instruction.STOP).Done);

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.True);
    }

    [Test]
    public void ProofMode_ContractVerifierThatReverts_InvalidatesTransaction()
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done);

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.False);
    }

    [TestCase("msg", true)]
    [TestCase("other", false)]
    public void ProofMode_ContractVerifier_ReceivesKeyMsgProofAsCalldata(string expectedMsg, bool executes)
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] check = Prepare.EvmCode.PushData(32).Op(Instruction.CALLDATALOAD).PushData(Keccak.Compute(expectedMsg).Bytes.ToArray()).Op(Instruction.EQ).Done;
        DeployContract(Recipient, BranchOnStackTop(check,
            Prepare.EvmCode.Op(Instruction.STOP).Done,
            Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done));

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.EqualTo(executes));
    }

    private static byte[] EchoProofVerifierCode(params byte[] prelude) =>
    [
        .. prelude,
        .. Prepare.EvmCode.PushData(32).Op(Instruction.CALLDATALOAD).PushData(0).Op(Instruction.MSTORE)
            .PushData(32).PushData(0).Op(Instruction.RETURN).Done,
    ];

    private static Transaction ContractProofTx(Address verifier, ulong gasLimit = ProofFrameGasLimit)
    {
        byte[] key = Keccak.Compute("contract claim").Bytes.ToArray();
        return ProofTx(ProofFrame(verifier, key, Keccak.Compute("msg").Bytes.ToArray(), key, gasLimit),
            Frame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null));
    }

    [Test]
    public void ProofMode_PureContractVerifier_ClaimHolds()
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, EchoProofVerifierCode());

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.True);
    }

    [TestCase(Instruction.CALLER)]
    [TestCase(Instruction.ADDRESS)]
    [TestCase(Instruction.TIMESTAMP)]
    [TestCase(Instruction.SELFBALANCE)]
    public void ProofMode_PureContractVerifier_ContextOpcodeInvalidates(Instruction opcode)
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, EchoProofVerifierCode((byte)opcode, (byte)Instruction.POP));

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.False);
    }

    [Test]
    public void ProofMode_PureContractVerifier_LaterEipOpcodeInvalidates()
    {
        UseProofMode();
        _spec.IsEip7979Enabled = true;
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] subroutine =
        [
            (byte)Instruction.PUSH1, 5, (byte)Instruction.JUMP,
            (byte)Instruction.CALLDEST, (byte)Instruction.RETURNSUB,
            (byte)Instruction.JUMPDEST, (byte)Instruction.PUSH1, 3, (byte)Instruction.CALLSUB,
        ];
        DeployContract(Recipient, EchoProofVerifierCode(subroutine));

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.False);
    }

    [TestCase(Instruction.CLZ)]
    [TestCase(Instruction.MCOPY)]
    [TestCase(Instruction.GAS)]
    public void ProofMode_PureContractVerifier_BaseForkOpcodeAllowed(Instruction opcode)
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] prelude = opcode switch
        {
            Instruction.CLZ => Prepare.EvmCode.PushData(1).Op(Instruction.CLZ).Op(Instruction.POP).Done,
            Instruction.GAS => Prepare.EvmCode.Op(Instruction.GAS).Op(Instruction.POP).Done,
            _ => Prepare.EvmCode.PushData(0).PushData(0).PushData(0).Op(Instruction.MCOPY).Done,
        };
        DeployContract(Recipient, EchoProofVerifierCode(prelude));

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.True);
    }

    [Test]
    public void ProofMode_PureContractVerifier_SloadInvalidates()
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, EchoProofVerifierCode(Prepare.EvmCode.PushData(0).Op(Instruction.SLOAD).Op(Instruction.POP).Done));

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.False);
    }

    [Test]
    public void ProofMode_PureContractVerifier_StaticCallToPrecompileAllowed_CallToContractInvalidates([Values] bool toPrecompile)
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, Prepare.EvmCode.Op(Instruction.STOP).Done);
        Address callee = toPrecompile ? PrecompiledAddresses.Identity : Observer;
        byte[] call = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0)
            .PushData(callee).PushData(10_000).Op(Instruction.STATICCALL).Op(Instruction.POP).Done;
        DeployContract(Recipient, EchoProofVerifierCode(call));

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.EqualTo(toPrecompile));
    }

    [TestCase(0x01, 2999)]
    [TestCase(0x01, 3000)]
    [TestCase(0x02, 59)]
    [TestCase(0x02, 60)]
    public void ProofMode_PureContractVerifier_PrecompileCallWithTooLittleGas_DoesNotHaltTheFrame(int precompile, int gas)
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        byte[] call = Prepare.EvmCode.PushData(0).PushData(0).PushData(0).PushData(0)
            .PushData(precompile).PushData(gas).Op(Instruction.STATICCALL).Op(Instruction.POP).Done;
        DeployContract(Recipient, EchoProofVerifierCode(call));

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.True);
    }

    [Test]
    public void ProofMode_CodelessVerifier_InvalidatesTransaction()
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.False);
    }

    [Test]
    public void ProofMode_DelegatedVerifier_InvalidatesTransaction()
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Observer, EchoProofVerifierCode());
        DeployContract(Recipient, [.. Eip7702Constants.DelegationHeader, .. Observer.Bytes]);

        Assert.That(Process(ContractProofTx(Recipient)).TransactionExecuted, Is.False);
    }

    [TestCase(ProofFrameGasLimit, true)]
    [TestCase(100UL, false)]
    public void ProofMode_PrecompileVerifierGasLimit_BoundsVerification(ulong gasLimit, bool executes)
    {
        UseProofMode();
        _stateProvider.CreateAccount(Sender, 1.Ether);
        _stateProvider.Commit(Spec);
        TxFrame proofFrame = ProofFrame(PrecompiledAddresses.Secp256k1Verifier, PaddedKey(Sender), new byte[32], new byte[65], gasLimit);
        Transaction tx = ProofTx(proofFrame, ProofSelfVerifyFrame(), Frame(FrameMode.Sender, target: Recipient));
        SignSecp256k1Proof(tx, 0, TestItem.PrivateKeyA);

        Assert.That(Process(tx).TransactionExecuted, Is.EqualTo(executes));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void ProofMode_TxParamProofCount_ReturnsLeadingProofFrames(int proofFrames)
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, EchoProofVerifierCode());
        DeployContract(Observer, Prepare.EvmCode
            .PushData(0x0B).Op(Instruction.TXPARAM).PushData(0).Op(Instruction.SSTORE)
            .Op(Instruction.STOP).Done);
        TxFrame proofFrame = ContractProofTx(Recipient).Frames![0];
        TxFrame[] frames = [.. Enumerable.Repeat(proofFrame, proofFrames),
            Frame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null),
            Frame(FrameMode.Default, target: Observer)];

        bool executed = Process(ProofTx(frames)).TransactionExecuted;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed, Is.True);
            Assert.That(StorageAt(new StorageCell(Observer, 0)), Is.EqualTo((UInt256)proofFrames));
        }
    }

    [TestCase(1, true, TestName = "ProofMode_DefaultCodePayer_ApprovesWithDataNamingItsClaim")]
    [TestCase(0, false, TestName = "ProofMode_DefaultCodePayer_RejectsDataNamingAnotherClaim")]
    public void ProofMode_DefaultCodePayer_ChecksProofIndexInData(int dataProofIndex, bool executes)
    {
        UseProofMode();
        Address sponsor = TestItem.AddressB;
        _stateProvider.CreateAccount(sponsor, 1.Ether);
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecution));
        DeployContract(Recipient, EchoProofVerifierCode());
        TxFrame contractProof = ContractProofTx(Recipient).Frames![0];
        TxFrame payerProof = ProofFrame(PrecompiledAddresses.Secp256k1Verifier, PaddedKey(sponsor), new byte[32], new byte[65]);
        Transaction tx = ProofTx(contractProof, payerProof,
            Frame(FrameMode.Verify, FrameFlags.ApproveExecution, target: null),
            new TxFrame(FrameMode.Verify, FrameFlags.ApprovePayment, sponsor, gasLimit: 200_000, UInt256.Zero, new byte[] { (byte)dataProofIndex }),
            Frame(FrameMode.Sender, target: Observer));
        SignSecp256k1Proof(tx, 1, TestItem.PrivateKeyB);

        Assert.That(Process(tx).TransactionExecuted, Is.EqualTo(executes));
    }

    [Test]
    public void ProofMode_ProofFrameChargesFullExecutionLimit()
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, EchoProofVerifierCode());

        UInt256 start = _stateProvider.GetBalance(Sender);
        bool firstExecuted = Process(ContractProofTx(Recipient)).TransactionExecuted;
        UInt256 afterFirst = _stateProvider.GetBalance(Sender);
        Transaction second = ContractProofTx(Recipient, ProofFrameGasLimit + 100_000);
        second.Nonce = 1;
        bool secondExecuted = Process(second).TransactionExecuted;
        UInt256 afterSecond = _stateProvider.GetBalance(Sender);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstExecuted, Is.True);
            Assert.That(secondExecuted, Is.True);
            Assert.That((afterFirst - afterSecond) - (start - afterFirst), Is.EqualTo((UInt256)100_000));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ProofMode_ContractVerifier_OwnAccessSets_WarmNothingForLaterFrames(bool measureVerifier)
    {
        UseProofMode();
        DeploySmartSender(ApproveCode(FrameFlags.ApproveExecutionAndPayment));
        DeployContract(Recipient, EchoProofVerifierCode());
        DeployContract(Observer, Prepare.EvmCode
            .Op(Instruction.GAS)
            .PushData(measureVerifier ? Recipient : Sender).Op(Instruction.BALANCE).Op(Instruction.POP)
            .Op(Instruction.GAS).Op(Instruction.SWAP1).Op(Instruction.SUB)
            .PushData(0).Op(Instruction.SSTORE).Done);
        Transaction proofTx = ContractProofTx(Recipient);
        Transaction tx = ProofTx(proofTx.Frames![0], proofTx.Frames[1], Frame(FrameMode.Sender, target: Observer));

        bool executed = Process(tx).TransactionExecuted;
        ulong accessGas = measureVerifier ? _spec.GasCosts.ColdAccountAccessCost : GasCostOf.WarmStateRead;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed, Is.True);
            Assert.That(StorageAt(new StorageCell(Observer, 0)), Is.EqualTo((UInt256)(accessGas + GasCostOf.VeryLow + GasCostOf.Base * 2)));
        }
    }
}
